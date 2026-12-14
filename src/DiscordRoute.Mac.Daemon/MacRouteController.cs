using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using DiscordRoute.Core.Diagnostics;
using DiscordRoute.Core.Engines;
using DiscordRoute.Core.Health;
using DiscordRoute.Core.Runtime;
using DiscordRoute.Core.WireGuard;

namespace DiscordRoute.Mac;

/// <summary>
/// The daemon's brain, the macOS counterpart of the Windows RouteController: keeps routing on or off
/// as requested, picks the mode with the shared <see cref="RoutePlanner"/>, starts sing-box with a TUN
/// limited to Discord's ranges, applies the Discord-only DNS fix when the system resolver lies,
/// samples health every 5 s and restarts the engine when it fails.
/// </summary>
sealed class MacRouteController : IAsyncDisposable
{
    readonly object _gate = new();
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(8) };
    RouteSettings _settings;
    CancellationTokenSource? _runCts;
    Task? _runTask;
    volatile RouteStatus _status = new(RouteState.Off, null, "Off", null, 0, false);
    int _discordCount;
    DateTime _discordCountAt;
    TimeSpan _ownCpu;
    DateTime _ownSampleAt = DateTime.UtcNow;

    public MacRouteController() => _settings = RouteSettings.Load(MacPaths.Settings);

    public RouteStatus Status
    {
        get
        {
            if (DateTime.UtcNow - _discordCountAt > TimeSpan.FromSeconds(5))
            {
                var procs = Process.GetProcessesByName("Discord");
                _discordCount = procs.Length;
                foreach (var p in procs) p.Dispose();
                _discordCountAt = DateTime.UtcNow;
            }
            return _status with { DiscordProcesses = _discordCount };
        }
    }

    public RouteSettings Settings { get { lock (_gate) return Clone(_settings); } }

    public string Diagnostics()
    {
        var (name, index) = MacNet.DefaultInterface();
        return $"daemon pid {Environment.ProcessId}; default interface {name ?? "none"} (index {index}); " +
               $"resolver files {(ResolverFiles.AnyApplied() ? "applied" : "none")}; state {_status.State} {_status.Mode}";
    }

    /// <summary>Called once when the daemon starts: clean up after a crash, then restore the last choice.</summary>
    public void OnStart()
    {
        TryRemoveDnsFix();
        SingBoxEngine.KillLeftover();
        if (_settings.TurnOnAtStartup && _settings.Enabled) Enable();
        else Log.Write("Routing is off (turn-on-at-startup disabled or last state off).");
    }

    public void Enable()
    {
        lock (_gate)
        {
            _settings.Enabled = true; _settings.Save(MacPaths.Settings);
            if (_runTask is { IsCompleted: false }) return;
            _runCts = new CancellationTokenSource();
            var ct = _runCts.Token;
            _runTask = Task.Run(() => RunLoopAsync(ct), ct);
        }
    }

    public async Task DisableAsync(bool persist = true)
    {
        Task? t; CancellationTokenSource? cts;
        lock (_gate)
        {
            if (persist) { _settings.Enabled = false; _settings.Save(MacPaths.Settings); }
            t = _runTask; cts = _runCts; _runTask = null; _runCts = null;
        }
        if (cts is not null) await cts.CancelAsync();
        if (t is not null) { try { await t; } catch (OperationCanceledException) { } }
        _status = new(RouteState.Off, null, "Off", null, 0, false);
    }

    public async Task UpdateSettingsAsync(RouteSettings s)
    {
        bool restart;
        lock (_gate)
        {
            restart = _settings.Enabled && (s.Mode != _settings.Mode || s.RouteVoiceUdp != _settings.RouteVoiceUdp
                || s.WireGuardConfPath != _settings.WireGuardConfPath || s.DnsFix != _settings.DnsFix || s.ForceBypassLadder != _settings.ForceBypassLadder);
            s.Enabled = _settings.Enabled;
            s.ExtraAppPaths = [];          // Windows only: macOS captures by destination
            _settings = Clone(s); _settings.Save(MacPaths.Settings);
        }
        if (restart) { await DisableAsync(persist: false); Enable(); }
    }

    static void TryRemoveDnsFix()
    {
        try { var n = ResolverFiles.Remove(); if (n > 0) Log.Write($"DNS fix: removed {n} resolver files."); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write("Could not remove resolver files: " + e.Message); }
    }

    async Task RunLoopAsync(CancellationToken ct)
    {
        try { await RunLoopCoreAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e)
        {
            Log.Write("Routing loop crashed: " + e);
            _status = new(RouteState.Error, null, "Internal error: " + e.GetBaseException().Message, null, 0, false);
        }
        finally { TryRemoveDnsFix(); }
    }

    async Task RunLoopCoreAsync(CancellationToken ct)
    {
        var retry = TimeSpan.FromSeconds(5);
        while (!ct.IsCancellationRequested)
        {
            var s = Settings;
            _status = new(RouteState.Starting, null, "Checking your network", null, 0, false);
            TryRemoveDnsFix();                    // judge the system resolver without our own files in the way
            RouteMode mode = RouteMode.Dpi; bool udp = false;
            try
            {
                var plan = await RoutePlanner.ChooseAsync(s, Log.Write, ct);
                (mode, udp) = (plan.Mode, plan.Udp);
                var detail = plan.Detail;
                var dnsFix = s.DnsFix switch { "on" => true, "off" => false, _ => plan.DnsPoisoned == true };
                var voiceIps = udp ? await DiscordRoutes.VoiceRegionIpsAsync(_http, ct) : null;
                var routes = await DiscordRoutes.BuildAsync((h, c) => BlockingProbe.ResolveDohAsync(h, c, plan.DohServer), ct, voiceIps);
                Log.Write($"Plan: {mode}, voice {(udp ? "routed" : "native")}, strong fragment {plan.StrongFragment}, " +
                          $"system DNS poisoned {plan.DnsPoisoned?.ToString() ?? "unknown"}, DNS fix {(dnsFix ? "on" : "off")}; routes {string.Join(", ", routes)}");
                _status = new(RouteState.Starting, mode.ToString(), "Starting engines", null, 0, udp);

                WireGuardConfig? wg = null; string? wgIp = null;
                if (mode == RouteMode.WireGuard)
                {
                    wg = WireGuardConfig.Parse(await File.ReadAllTextAsync(s.WireGuardConfPath!, ct));
                    var host = wg.Peers[0].EndpointHost;
                    wgIp = IPAddress.TryParse(host, out var ip) ? ip.ToString()
                        : (await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct)).FirstOrDefault()?.ToString()
                          ?? throw new InvalidOperationException($"cannot resolve {host}");
                }

                // Same ladder as Windows: lightest first; the forged-hello variants only when the quick probes all failed.
                var variants = plan.NeedsLadder
                    ? new (string Name, bool Strong, string? Spoof)[]
                      {
                          ("record split + forged hello (wrong-sequence)", true, "wrong-sequence"),
                          ("record split + forged hello (wrong-md5)", false, "wrong-md5"),
                          ("record split + forged hello (wrong-checksum)", false, "wrong-checksum"),
                      }
                    : [("standard", plan.StrongFragment, null)];
                SingBoxConfig.Options Template((string Name, bool Strong, string? Spoof) v, bool fragmentAll) =>
                    new(mode, 0, "", "", 0, "", "", wg, wgIp, fragmentAll, StrongFragment: v.Strong,
                        DnsListen: dnsFix ? "127.0.0.1" : null, DnsListenPort: MacPaths.DnsPort,
                        SpoofSni: v.Spoof is null ? null : "www.google.com", SpoofMethod: v.Spoof,
                        DohServer: plan.DohServer, Tun: new SingBoxConfig.TunOptions(routes));

                SingBoxEngine? engine = null;
                foreach (var v in variants)
                {
                    var candidate = await SingBoxEngine.CreateAsync(Template(v, plan.FragmentAll), ct);
                    try { candidate.Start(); await candidate.WaitReadyAsync(ct); }
                    catch (Exception e) when (variants.Length > 1 && !ct.IsCancellationRequested)
                    {
                        Log.Write($"Bypass could not start: {v.Name} ({e.GetBaseException().Message})");
                        candidate.Dispose();
                        continue;
                    }
                    catch { candidate.Dispose(); throw; }
                    if (variants.Length == 1) { engine = candidate; break; }

                    _status = new(RouteState.Starting, mode.ToString(), "Trying " + v.Name, null, 0, udp);
                    var h = await candidate.Health.SampleAsync(() => Usage(candidate), udpProbes: 1, ct);
                    if (h.TcpOk)
                    {
                        Log.Write($"Bypass works: {v.Name} ({h.TcpMs:F0} ms)");
                        engine = candidate;
                        detail = "DPI bypass (direct connection)";
                        break;
                    }
                    Log.Write($"Bypass failed: {v.Name} ({h.TcpError ?? "no answer"})");
                    candidate.Dispose();
                }
                if (engine is null)
                {
                    // Nothing got through: keep the first variant running (fragmenting every TLS hello) and say so.
                    engine = await SingBoxEngine.CreateAsync(Template(variants[0], fragmentAll: true), ct);
                    engine.Start();
                    await engine.WaitReadyAsync(ct);
                }

                try
                {
                    if (dnsFix)
                    {
                        var n = ResolverFiles.Apply(MacPaths.DnsPort);
                        Log.Write($"DNS fix: {n} resolver files point Discord's domains at 127.0.0.1:{MacPaths.DnsPort}.");
                        detail += ". Discord DNS fixed";
                    }
                    _status = new(RouteState.On, mode.ToString(), detail, null, 0, udp);
                    Log.Write($"On: {detail}");
                    retry = TimeSpan.FromSeconds(5);
                    await MonitorAsync(engine, mode, detail, udp, ct);
                }
                finally
                {
                    TryRemoveDnsFix();             // names back to the normal resolver before the local one goes away
                    engine.Dispose();
                    Log.Write("Engine stopped.");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception e)
            {
                TryRemoveDnsFix();
                Log.Write("Engine error: " + e);
                _status = new(RouteState.Error, mode.ToString(), e.GetBaseException().Message, null, 0, udp);
                await Task.Delay(retry, ct);
                retry = TimeSpan.FromSeconds(Math.Min(60, retry.TotalSeconds * 2));
            }
        }
    }

    /// <summary>Runs until cancelled: health every 5 s, engine restart with backoff, fresh handshake for a stuck tunnel.</summary>
    async Task MonitorAsync(SingBoxEngine engine, RouteMode mode, string detail, bool udp, CancellationToken ct)
    {
        using var wake = new SemaphoreSlim(0);
        engine.Exited += () => { try { wake.Release(); } catch (ObjectDisposedException) { } };
        var backoff = TimeSpan.FromSeconds(1);
        int fails = 0;
        while (!ct.IsCancellationRequested)
        {
            if (!engine.Running)
            {
                Log.Write($"sing-box exited (code {engine.ExitCode}); restarting in {backoff.TotalSeconds:F0} s");
                _status = new(RouteState.Starting, mode.ToString(), "Starting engines", null, 0, udp);
                await Task.Delay(backoff, ct);
                backoff = TimeSpan.FromSeconds(Math.Min(30, backoff.TotalSeconds * 2));
                engine.Start();
                try { await engine.WaitReadyAsync(ct); }
                catch (Exception e) when (e is not OperationCanceledException) { Log.Write("Restart failed: " + e.Message); continue; }
                Log.Write("sing-box is back.");
            }

            var sample = await engine.Health.SampleAsync(() => Usage(engine), udpProbes: 5, ct);
            _status = new(RouteState.On, mode.ToString(), detail, sample, 0, udp);
            await File.AppendAllTextAsync(Path.Combine(MacPaths.Runtime, "stats.jsonl"), JsonSerializer.Serialize(sample) + "\n", ct);

            if (sample.TcpOk) { fails = 0; backoff = TimeSpan.FromSeconds(1); }
            else if (++fails >= 3 && mode == RouteMode.WireGuard)
            {
                Log.Write("3 failed probes in a row: restarting sing-box for a fresh WireGuard handshake");
                engine.Stop(TimeSpan.FromSeconds(3));
                fails = 0;
                continue;
            }
            await wake.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
    }

    /// <summary>sing-box plus the daemon itself: what DiscordRoute costs in total.</summary>
    (double, double) Usage(SingBoxEngine engine)
    {
        var (cpu, mem) = engine.Sample();
        using var self = Process.GetCurrentProcess();
        var now = DateTime.UtcNow;
        var own = self.TotalProcessorTime;
        var ownPct = (own - _ownCpu).TotalMilliseconds / Math.Max(1, (now - _ownSampleAt).TotalMilliseconds) * 100 / Environment.ProcessorCount;
        _ownCpu = own; _ownSampleAt = now;
        return (Math.Round(cpu + ownPct, 2), Math.Round(mem + self.WorkingSet64 / 1048576.0, 1));
    }

    static RouteSettings Clone(RouteSettings s) => JsonSerializer.Deserialize<RouteSettings>(JsonSerializer.Serialize(s))!;

    public async ValueTask DisposeAsync()
    {
        await DisableAsync(persist: false);
        _http.Dispose();
    }
}
