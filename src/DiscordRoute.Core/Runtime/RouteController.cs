using System.Net;
using System.Text.Json;
using DiscordRoute.Core.Diagnostics;
using DiscordRoute.Core.Discord;
using DiscordRoute.Core.Engines;
using DiscordRoute.Core.Health;

namespace DiscordRoute.Core.Runtime;

/// <summary>Machine-wide settings, owned by the service (%ProgramData%\DiscordRoute\settings.json).</summary>
public sealed class RouteSettings
{
    /// <summary>Turn routing on when Windows starts (the service starts at boot either way).</summary>
    public bool TurnOnAtStartup { get; set; } = true;
    /// <summary>auto | dpi | wireguard</summary>
    public string Mode { get; set; } = "auto";
    public string? WireGuardConfPath { get; set; }
    /// <summary>DPI mode only: also send Discord's UDP (voice) through the engine. Off keeps voice on the native path.</summary>
    public bool RouteVoiceUdp { get; set; }
    /// <summary>Discord-only DNS fix (NRPT): auto = only when the system resolver gives wrong answers for Discord; on; off.</summary>
    public string DnsFix { get; set; } = "auto";
    /// <summary>Testing aid (not in the UI): skip the quick probes and run the forged-hello ladder.</summary>
    public bool ForceBypassLadder { get; set; }
    /// <summary>Extra folders or executables to route like Discord (e.g. Vesktop, a portable Discord).</summary>
    public List<string> ExtraAppPaths { get; set; } = [];
    /// <summary>Last state the user chose; with TurnOnAtStartup it is restored after a reboot.</summary>
    public bool Enabled { get; set; }

    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    public static RouteSettings Load(string path)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<RouteSettings>(File.ReadAllText(path), Json) ?? new() : new(); }
        catch (JsonException) { return new(); }
    }
    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, Json));
    }
}

public enum RouteState { Off, Starting, On, WaitingForDiscord, Error }

public sealed record RouteStatus(
    RouteState State,
    string? Mode,
    string Detail,
    HealthSample? Last,
    int DiscordProcesses,
    bool CapturesUdp);

/// <summary>Request/response for the local named pipe (one JSON line each way).</summary>
public sealed record PipeRequest(string Cmd, RouteSettings? Settings = null);
public sealed record PipeResponse(bool Ok, string? Error = null, RouteStatus? Status = null, RouteSettings? Settings = null);

/// <summary>
/// The service's brain: keeps routing on or off as requested, picks the mode, restarts on failure,
/// and restarts the engines when Discord installs appear or disappear.
/// </summary>
public sealed class RouteController : IAsyncDisposable
{
    readonly string _engineBinDir, _runtimeDir, _settingsPath;
    readonly Action<string> _log;
    readonly object _gate = new();
    string[] _lastSeen = ["(none yet)"];
    RouteSettings _settings;
    CancellationTokenSource? _runCts;
    Task? _runTask;
    volatile RouteStatus _status = new(RouteState.Off, null, "Off", null, 0, false);

    public RouteController(string engineBinDir, string runtimeDir, string settingsPath, Action<string> log)
    {
        _engineBinDir = engineBinDir; _runtimeDir = runtimeDir; _settingsPath = settingsPath; _log = log;
        _settings = RouteSettings.Load(settingsPath);
    }

    int _discordCount; DateTime _discordCountAt;
    /// <summary>Current status; the Discord process count is refreshed at most every 5 s (it enumerates processes).</summary>
    public RouteStatus Status
    {
        get
        {
            if (DateTime.UtcNow - _discordCountAt > TimeSpan.FromSeconds(5))
            {
                _discordCount = DiscordLocator.FindProcesses(DiscordLocator.FindInstalls()).Count;
                _discordCountAt = DateTime.UtcNow;
            }
            return _status with { DiscordProcesses = _discordCount };
        }
    }
    public RouteSettings Settings { get { lock (_gate) return Clone(_settings); } }

    /// <summary>Diagnostics for the pipe: what detection sees from the service account.</summary>
    public string Diagnostics()
    {
        var dirs = DiscordLocator.ScannedDirs();
        var installs = DiscordLocator.FindInstalls();
        return $"user={Environment.UserName} scanned=[{string.Join(", ", dirs)}] installs=[{string.Join(", ", installs.Select(i => $"{i.Flavor}:{i.CurrentVersion}:{(i.Uninstalled ? "uninstalled" : "ok")}:{i.Root}"))}]";
    }

    /// <summary>Called once when the service starts.</summary>
    public void OnServiceStart()
    {
        TryRemoveDnsFix(); // rules left by a crash or power loss: start from a clean resolver
        if (_settings.TurnOnAtStartup && _settings.Enabled) Enable();
        else _log("Routing is off (turn-on-at-startup disabled or last state off).");
    }

    public void Enable()
    {
        lock (_gate)
        {
            _settings.Enabled = true; _settings.Save(_settingsPath);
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
            if (persist) { _settings.Enabled = false; _settings.Save(_settingsPath); }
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
            restart = _settings.Enabled && (s.Mode != _settings.Mode || s.RouteVoiceUdp != _settings.RouteVoiceUdp || s.WireGuardConfPath != _settings.WireGuardConfPath
                || s.DnsFix != _settings.DnsFix || s.ForceBypassLadder != _settings.ForceBypassLadder
                || !s.ExtraAppPaths.SequenceEqual(_settings.ExtraAppPaths, StringComparer.OrdinalIgnoreCase));
            s.Enabled = _settings.Enabled;
            _settings = Clone(s); _settings.Save(_settingsPath);
        }
        if (restart) { await DisableAsync(persist: false); Enable(); }
    }

    /// <summary>Removes DiscordRoute's NRPT rules; failures are logged, never thrown.</summary>
    void TryRemoveDnsFix()
    {
        try { DnsPolicy.Remove(); }
        catch (Exception e) { _log("Could not remove DNS rules: " + e.Message); }
    }

    async Task RunLoopAsync(CancellationToken ct)
    {
        try { await RunLoopCoreAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e)
        {
            _log("Routing loop crashed: " + e);
            _status = new(RouteState.Error, null, "Internal error: " + e.GetBaseException().Message, null, 0, false);
        }
        finally { TryRemoveDnsFix(); }      // routing off: Discord names go back to the normal resolver
    }

    async Task RunLoopCoreAsync(CancellationToken ct)
    {
        var retry = TimeSpan.FromSeconds(5);
        while (!ct.IsCancellationRequested)
        {
            var installs = DiscordLocator.FindInstalls().Where(i => !i.Uninstalled).Select(i => i.Root).Order().ToArray();
            if (!installs.SequenceEqual(_lastSeen))
            {
                _log($"Discord installs: [{string.Join(", ", installs)}] (scanned: {string.Join(", ", DiscordLocator.ScannedDirs())})");
                _lastSeen = installs;
            }
            var extra = Settings.ExtraAppPaths
                .Where(p => Directory.Exists(p) || File.Exists(p))
                .Select(p => Directory.Exists(p) ? p.TrimEnd('\\') + "\\" : p)
                .ToList();

            var s = Settings;
            _status = new(RouteState.Starting, null, "Checking your network", null, 0, false);
            TryRemoveDnsFix();                    // judge the system resolver without our own rules in the way
            var plan = await ChooseModeAsync(s, ct);
            var (mode, udp, detail) = (plan.Mode, plan.Udp, plan.Detail);
            var dnsFix = s.DnsFix switch { "on" => true, "off" => false, _ => plan.DnsPoisoned == true };
            string? dnsListen = dnsFix && DnsPolicy.ResolverPortFree() ? DnsPolicy.ResolverIp.ToString() : null;
            _log($"Plan: {mode}, voice UDP {(udp ? "captured" : "native")}, strong fragment {plan.StrongFragment}, " +
                 $"system DNS poisoned {plan.DnsPoisoned?.ToString() ?? "unknown"}, DNS fix {(dnsFix ? dnsListen ?? "1.1.1.1" : "off")}");
            _status = new(RouteState.Starting, mode.ToString(), "Starting engines", null, 0, udp);

            try
            {
                // Bypass variants, lightest first. Only when the quick probes all failed is there more
                // than one: then each forged-hello method is started and kept only if discord.com
                // actually answers through it (Superonline/Vodafone style DPI needs a fake hello).
                var variants = plan.NeedsLadder
                    ? new (string Name, bool Strong, string? Spoof)[]
                      {
                          ("record split + forged hello (wrong-sequence)", true, "wrong-sequence"),
                          ("record split + forged hello (wrong-md5)", false, "wrong-md5"),
                          ("record split + forged hello (wrong-checksum)", false, "wrong-checksum"),
                      }
                    : [("standard", plan.StrongFragment, null)];

                Orchestrator? orch = null;
                foreach (var v in variants)
                {
                    var candidate = new Orchestrator(new RunOptions(
                        mode, _engineBinDir, _runtimeDir, s.WireGuardConfPath, CaptureUdp: udp, ExtraCapturePaths: extra,
                        FragmentAllTls: plan.FragmentAll, ProxiFyreAsService: true,
                        StrongFragment: v.Strong, DnsListen: dnsListen,
                        SpoofSni: v.Spoof is null ? null : "www.google.com", SpoofMethod: v.Spoof, DohServer: plan.DohServer), _log);
                    try { await candidate.StartAsync(ct); }
                    catch (Exception e) when (variants.Length > 1 && !ct.IsCancellationRequested)
                    {
                        // A variant that cannot even start (e.g. spoofing unsupported here) is skipped.
                        _log($"Bypass could not start: {v.Name} ({e.GetBaseException().Message})");
                        await candidate.DisposeAsync();
                        continue;
                    }
                    catch { await candidate.DisposeAsync(); throw; }
                    if (variants.Length == 1) { orch = candidate; break; }

                    _status = new(RouteState.Starting, mode.ToString(), "Trying " + v.Name, null, 0, udp);
                    var h = await candidate.ProbeOnceAsync(ct);
                    if (h.TcpOk)
                    {
                        _log($"Bypass works: {v.Name} ({h.TcpMs:F0} ms)");
                        orch = candidate;
                        detail = "DPI bypass (direct connection)";
                        break;
                    }
                    _log($"Bypass failed: {v.Name} ({h.TcpError ?? "no answer"})");
                    await candidate.DisposeAsync();
                }
                if (orch is null)
                {
                    // Nothing got through: keep the first variant running and say so.
                    var v = variants[0];
                    orch = new Orchestrator(new RunOptions(
                        mode, _engineBinDir, _runtimeDir, s.WireGuardConfPath, CaptureUdp: udp, ExtraCapturePaths: extra,
                        FragmentAllTls: true, ProxiFyreAsService: true, StrongFragment: v.Strong, DnsListen: dnsListen,
                        SpoofSni: v.Spoof is null ? null : "www.google.com", SpoofMethod: v.Spoof, DohServer: plan.DohServer), _log);
                    await orch.StartAsync(ct);
                }

                await using var running = orch;
                if (dnsFix)
                {
                    // Local DoH resolver when port 53 on 127.0.0.53 is free, else Cloudflare directly.
                    DnsPolicy.Apply(dnsListen ?? "1.1.1.1");
                    detail += ". Discord DNS fixed";
                }
                if (installs.Length == 0) detail += ". Discord is not installed yet: its installer is routed too";
                _status = new(RouteState.On, mode.ToString(), detail, null, 0, udp);
                retry = TimeSpan.FromSeconds(5);

                using var watch = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _ = WatchInstallsAsync(installs, watch);
                await running.MonitorAsync(sample => _status = new(RouteState.On, mode.ToString(), detail, sample, 0, udp), watch.Token)
                    .ContinueWith(_ => { }, TaskScheduler.Default);
                if (ct.IsCancellationRequested) break;
                _log("User profiles changed: restarting engines.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception e)
            {
                TryRemoveDnsFix();
                _log("Engine error: " + e);
                _status = new(RouteState.Error, mode.ToString(), e.GetBaseException().Message, null, 0, udp);
                await Task.Delay(retry, ct);
                retry = TimeSpan.FromSeconds(Math.Min(60, retry.TotalSeconds * 2));
            }
        }
    }

    /// <summary>
    /// Restarts the engines only when a user profile appears or disappears (capture targets are
    /// per profile). Discord installs, updates and uninstalls need no restart: every flavor's folder
    /// is captured up front, and a restart in the middle of an install would break its download.
    /// </summary>
    static async Task WatchInstallsAsync(string[] _, CancellationTokenSource cts)
    {
        var profiles = DiscordLocator.ScannedDirs().Order().ToArray();
        try
        {
            while (!cts.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(60), cts.Token);
                var now = DiscordLocator.ScannedDirs().Order().ToArray();
                if (!now.SequenceEqual(profiles, StringComparer.OrdinalIgnoreCase)) { await cts.CancelAsync(); return; }
            }
        }
        catch (OperationCanceledException) { }
    }
    /// <summary>What the network check decided for this run.</summary>
    sealed record Plan(RouteMode Mode, bool Udp, bool FragmentAll, bool StrongFragment, bool? DnsPoisoned, string Detail,
        string DohServer = "1.1.1.1", bool NeedsLadder = false);

    /// <summary>
    /// Picks a reachable DoH server, checks DNS (system resolver vs DoH), then in Automatic mode the
    /// lightest bypass that gets a Discord TLS handshake through: none, TLS record split, record split
    /// sent as separate TCP segments, the WireGuard profile if one is set, and otherwise the
    /// forged-hello ladder that is verified through the running engine.
    /// </summary>
    async Task<Plan> ChooseModeAsync(RouteSettings s, CancellationToken ct)
    {
        var doh = await BlockingProbe.PickDohServerAsync(ct) ?? "1.1.1.1";
        _log($"DoH server: {doh}");
        bool? poisoned = null;
        try { poisoned = await DnsPolicy.SystemDnsPoisonedAsync(ct, doh); }
        catch (Exception e) when (!ct.IsCancellationRequested) { _log("DNS check failed: " + e.GetBaseException().Message); }

        bool hasWg = !string.IsNullOrEmpty(s.WireGuardConfPath) && File.Exists(s.WireGuardConfPath);
        switch (s.Mode)
        {
            case "wireguard" when hasWg: return new(RouteMode.WireGuard, true, false, false, poisoned, "All Discord traffic goes through WireGuard", doh);
            case "wireguard": return new(RouteMode.Dpi, s.RouteVoiceUdp, false, false, poisoned, "WireGuard profile missing: using DPI bypass", doh);
            case "dpi": return new(RouteMode.Dpi, s.RouteVoiceUdp, false, false, poisoned, "DPI bypass (direct connection)", doh);
        }

        if (s.ForceBypassLadder)
            return new(RouteMode.Dpi, s.RouteVoiceUdp, false, true, poisoned, "DPI bypass (forced ladder test)", doh, NeedsLadder: true);

        try
        {
            var ips = await BlockingProbe.ResolveDohAsync("discord.com", ct, doh);
            var ip = IPAddress.Parse(ips.First());
            var plain = await BlockingProbe.CheckTlsAsync("discord.com", ip, TlsMode.Plain, ct);
            if (plain.Ok) return new(RouteMode.Dpi, s.RouteVoiceUdp, false, false, poisoned, "Discord is not blocked here; DPI bypass kept on standby", doh);
            var split = await BlockingProbe.CheckTlsAsync("discord.com", ip, TlsMode.RecordSplitAtSni, ct);
            if (split.Ok) return new(RouteMode.Dpi, s.RouteVoiceUdp, false, false, poisoned, "DPI bypass (direct connection)", doh);
            var strong = await BlockingProbe.CheckTlsAsync("discord.com", ip, TlsMode.RecordAndTcpSplit, ct);
            if (strong.Ok) return new(RouteMode.Dpi, s.RouteVoiceUdp, false, true, poisoned, "DPI bypass (direct connection)", doh);
            if (hasWg) return new(RouteMode.WireGuard, true, false, false, poisoned, "DPI bypass does not work here: using WireGuard", doh);
            return new(RouteMode.Dpi, s.RouteVoiceUdp, true, true, poisoned, "DPI bypass may not work on this network; add a WireGuard profile", doh, NeedsLadder: true);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            _log("Network check failed, defaulting to DPI mode: " + e.GetBaseException().Message);
            return new(RouteMode.Dpi, s.RouteVoiceUdp, false, false, poisoned, "DPI bypass (direct connection)", doh);
        }
    }

    static RouteSettings Clone(RouteSettings s) => JsonSerializer.Deserialize<RouteSettings>(JsonSerializer.Serialize(s))!;

    public async ValueTask DisposeAsync() => await DisableAsync(persist: false);
}
