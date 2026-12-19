using System.Net;
using System.Runtime.Versioning;
using System.Text.Json;
using DiscordRoute.Core.Desync;
using DiscordRoute.Core.Diagnostics;
using DiscordRoute.Core.Discord;
using DiscordRoute.Core.Engines;
using DiscordRoute.Core.Health;

namespace DiscordRoute.Core.Runtime;

/// <summary>
/// The service's brain: keeps routing on or off as requested, picks the mode, restarts on failure,
/// and restarts the engines when Discord installs appear or disappear.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class RouteController : IAsyncDisposable
{
    readonly string _engineBinDir, _runtimeDir, _settingsPath;
    readonly Action<string> _log;
    readonly object _gate = new();
    readonly SemaphoreSlim _restartGate = new(1, 1);
    readonly NetworkWatcher _network;
    string[] _lastSeen = ["(none yet)"];
    RouteSettings _settings;
    CancellationTokenSource? _runCts;
    Task? _runTask, _previousRun;
    volatile RouteStatus _status = new(RouteState.Off, null, "Off", null, 0, false);

    public RouteController(string engineBinDir, string runtimeDir, string settingsPath, Action<string> log)
    {
        _engineBinDir = engineBinDir; _runtimeDir = runtimeDir; _settingsPath = settingsPath; _log = log;
        _settings = RouteSettings.Load(settingsPath);
        // The bypass is chosen for one network: on another one (hotspot, other ISP) choose it again.
        _network = new NetworkWatcher(NetworkFingerprint.Compute, TimeSpan.FromSeconds(5), log);
        _network.Changed += (from, to) => _ = RestartAsync($"Network changed from [{(from.Length > 0 ? from : "none")}] to [{to}]: checking again.");
    }

    volatile int _discordCount;
    long _discordCountAt;   // UTC ticks of the last count
    int _counting;          // 1 while a count runs
    /// <summary>
    /// Current status, answered from memory. The Discord process count needs a walk over every process,
    /// which got slow while a game ran, and each status request used to run it inline (several at once
    /// when requests overlapped): the UI's requests then held every pipe instance ("All pipe instances
    /// are busy"). Now one background count runs at most every 5 s and requests get the last result.
    /// </summary>
    public RouteStatus Status
    {
        get
        {
            RefreshDiscordCount();
            return _status with { DiscordProcesses = _discordCount };
        }
    }

    void RefreshDiscordCount()
    {
        if (DateTime.UtcNow.Ticks - Interlocked.Read(ref _discordCountAt) < TimeSpan.TicksPerSecond * 5) return;
        if (Interlocked.CompareExchange(ref _counting, 1, 0) != 0) return;
        _ = Task.Run(() =>
        {
            try { _discordCount = DiscordLocator.FindProcesses(DiscordLocator.FindInstalls()).Count; }
            catch (Exception e) { _log("Counting Discord processes failed: " + e.GetBaseException().Message); }
            finally
            {
                Interlocked.Exchange(ref _discordCountAt, DateTime.UtcNow.Ticks);
                Volatile.Write(ref _counting, 0);
            }
        });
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
        RefreshDiscordCount();   // ready before the UI's first status request
        _network.Start();
        _log($"Network: {(_network.Last.Length > 0 ? _network.Last : "none yet")}");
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
            // A stop may still be tearing the engines down (an "on" right after an "off", a settings
            // change during a network-change restart): start only after it, never next to it.
            var previous = _previousRun;
            _runTask = Task.Run(async () =>
            {
                if (previous is not null) await previous.ContinueWith(_ => { }, TaskScheduler.Default);
                await RunLoopAsync(ct);
            }, ct);
        }
    }

    public async Task DisableAsync(bool persist = true)
    {
        Task? t; CancellationTokenSource? cts;
        lock (_gate)
        {
            if (persist) { _settings.Enabled = false; _settings.Save(_settingsPath); }
            t = _runTask; cts = _runCts; _runTask = null; _runCts = null;
            if (t is not null) _previousRun = t;
        }
        if (cts is not null) await cts.CancelAsync();
        if (t is not null) { try { await t; } catch (OperationCanceledException) { } }
        lock (_gate) { if (_runTask is null) _status = new(RouteState.Off, null, "Off", null, 0, false); }
    }

    public async Task UpdateSettingsAsync(RouteSettings s)
    {
        bool restart;
        lock (_gate)
        {
            restart = _settings.Enabled && (s.Mode != _settings.Mode || s.RouteVoiceUdp != _settings.RouteVoiceUdp || s.WireGuardConfPath != _settings.WireGuardConfPath
                || s.DnsFix != _settings.DnsFix || s.ForceBypassLadder != _settings.ForceBypassLadder || s.ForceMethod != _settings.ForceMethod
                || !s.ExtraAppPaths.SequenceEqual(_settings.ExtraAppPaths, StringComparer.OrdinalIgnoreCase));
            s.Enabled = _settings.Enabled;
            _settings = Clone(s); _settings.Save(_settingsPath);
        }
        if (restart) { await DisableAsync(persist: false); Enable(); }
    }

    /// <summary>
    /// Stops and starts routing so the network check runs again; does nothing while routing is off.
    /// Serialized, and the user's on/off choice is re-read after stopping so an "off" in between wins.
    /// </summary>
    async Task RestartAsync(string reason)
    {
        await _restartGate.WaitAsync();
        try
        {
            lock (_gate) { if (!_settings.Enabled || _runTask is null) return; }
            _log(reason);
            await DisableAsync(persist: false);
            lock (_gate) { if (!_settings.Enabled) return; }
            _status = new(RouteState.Starting, null, "Network changed: checking again", null, 0, false);
            Enable();
        }
        catch (Exception e) { _log("Restart after a network change failed: " + e.Message); }
        finally { _restartGate.Release(); }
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
            var plan = await RoutePlanner.ChooseAsync(s, _log, ct);
            var (mode, udp, detail) = (plan.Mode, plan.Udp, plan.Detail);
            var dnsFix = s.DnsFix switch { "on" => true, "off" => false, _ => plan.DnsPoisoned == true };
            string? dnsListen = dnsFix && DnsPolicy.ResolverPortFree() ? DnsPolicy.ResolverIp.ToString() : null;
            _log($"Plan: {mode}, voice UDP {(udp ? "captured" : "native")}, strong fragment {plan.StrongFragment}, " +
                 $"system DNS poisoned {plan.DnsPoisoned?.ToString() ?? "unknown"}, DNS fix {(dnsFix ? dnsListen ?? "1.1.1.1" : "off")}");
            _status = new(RouteState.Starting, mode.ToString(), "Starting engines", null, 0, udp);

            try
            {
                // DiscordRoute's own desync relay lives as long as the engines; disposed after them.
                await using var relay = new DesyncRelay(_log);
                relay.Start();
                (var orch, detail, udp) = await StartEnginesAsync(plan, mode, udp, s, extra, dnsListen, relay, ct);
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
                // "On" with every check failing looked healthy while Discord could not connect: after
                // three failed checks in a row the state says so, until one succeeds again.
                int failed = 0;
                await running.MonitorAsync(sample =>
                {
                    failed = sample.TcpOk ? 0 : failed + 1;
                    if (failed == UnreachableAfter) _log($"Discord unreachable through the engine ({UnreachableAfter} checks in a row): {sample.TcpError}");
                    else if (failed == 0 && _status.State == RouteState.Degraded) _log("Discord reachable again.");
                    _status = failed >= UnreachableAfter
                        ? new(RouteState.Degraded, mode.ToString(), Unreachable, sample, 0, udp)
                        : new(RouteState.On, mode.ToString(), detail, sample, 0, udp);
                }, watch.Token).ContinueWith(_ => { }, TaskScheduler.Default);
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

    const int UnreachableAfter = 3;
    const string Unreachable = "Discord is not reachable through the bypass right now";

    /// <summary>
    /// Starts the engines. In DPI mode each name Discord needs gets its own method first: a short-lived
    /// engine without ProxiFyre tries the ladder (<see cref="HostPlanner.Ladder"/>) lightest first, because
    /// a network can let one method through for one name and not another (Superonline: record split got
    /// discord.com through, not updates.discord.com, and Discord never gets past "Update failed" without its
    /// updater). The real engine then runs with those per-name routes and is checked on Discord's path.
    /// Every engine that is not kept is disposed, whatever fails or is cancelled.
    /// </summary>
    async Task<(Orchestrator Orch, string Detail, bool Udp)> StartEnginesAsync(RoutePlanner.Plan plan, RouteMode mode, bool udp,
        RouteSettings s, List<string> extra, string? dnsListen, DesyncRelay relay, CancellationToken ct)
    {
        bool voiceViaTunnel = false;
        Orchestrator Create(BypassMethod? def, IReadOnlyList<HostRoute>? routes) => new(new RunOptions(
            mode, _engineBinDir, _runtimeDir, s.WireGuardConfPath, CaptureUdp: udp || voiceViaTunnel, ExtraCapturePaths: extra,
            FragmentAllTls: plan.FragmentAll, ProxiFyreAsService: true, StrongFragment: plan.StrongFragment, DnsListen: dnsListen,
            DohServer: plan.DohServer, HostRoutes: routes, DefaultMethod: def, Relay: relay, UdpViaTunnel: voiceViaTunnel), _log);

        if (mode != RouteMode.Dpi) return (await StartOrDisposeAsync(Create(null, null), ct), plan.Detail, udp);

        _status = new(RouteState.Starting, mode.ToString(), FindingMethods, null, 0, udp);
        var (wg, wgIp) = await TryLoadTunnelAsync(s, ct);
        // Voice stays on the normal path in DPI mode; where the network drops its UDP, the tunnel carries it.
        // Checked while the trial runs: it is UDP to other servers, so the two do not disturb each other.
        var voiceTask = CheckVoiceAsync(plan.DohServer, ct);
        var choices = await ChooseMethodsAsync(plan, relay, wg, wgIp, ct);
        var voice = await voiceTask;
        voiceViaTunnel = voice == false && !udp && wg is not null;
        var (def, routes) = choices is null ? (plan.StrongFragment ? new BypassMethod(MethodKind.Fragment, true) : BypassMethod.RecordSplit, []) : HostPlanner.Routes(choices);
        if (routes.Count > 0) _log("Routes: " + string.Join("; ", routes.Select(r => $"{string.Join(", ", r.Domains)} -> {r.Method.Name}")) + $"; rest of Discord -> {def.Name}");

        var orch = await StartOrDisposeAsync(Create(def, routes), ct);
        try
        {
            var checks = await orch.CheckCriticalHostsAsync(ct);
            if (checks.Any(c => !c.Ok))
            {
                await Task.Delay(1500, ct);   // one more look: a single failure right after start is often a blip
                var again = await orch.CheckCriticalHostsAsync(ct);
                checks = checks.Zip(again, (a, b) => a.Ok ? a : b).ToArray();
            }
            _log("Engine check: " + string.Join(", ", checks.Select(c => c.Ok ? $"{c.Host} OK ({c.Ms:F0} ms)" : $"{c.Host} FAIL ({c.Error})")));
            int ok = checks.Count(c => c.Ok);
            string detail =
                ok == 0 ? "DPI bypass may not work on this network; add a WireGuard profile"
                : ok < checks.Length ? "Some Discord servers are still blocked on this network; add a WireGuard profile"
                : routes.Any(r => r.Method.Kind == MethodKind.Tunnel) || def.Kind == MethodKind.Tunnel ? "DPI bypass, some Discord servers through WireGuard"
                : routes.Count > 0 || def.Kind is MethodKind.Desync or MethodKind.Spoof ? "DPI bypass (direct connection, per-server methods)"
                : plan.Detail;
            if (voiceViaTunnel) detail += VoiceTunnelled;
            else if (voice == false && !udp) detail += VoiceBlocked;
            return (orch, detail, udp || voiceViaTunnel);
        }
        catch { await orch.DisposeAsync(); throw; }
    }

    const string FindingMethods = "Finding a method for each Discord server";
    const string VoiceTunnelled = ". Voice through WireGuard";
    const string VoiceBlocked = ". Voice may be blocked here; add a WireGuard profile";

    /// <summary>True or false when Discord's voice region servers answered or not on the normal path; null when it cannot tell.</summary>
    async Task<bool?> CheckVoiceAsync(string doh, CancellationToken ct)
    {
        try
        {
            var r = await VoiceProbe.CheckAsync(ct, dohServer: doh);
            if (r.Count == 0) return null;
            _log("Voice check (UDP 19302): " + string.Join(", ", r.Select(v => v.Ok ? $"{v.Region} OK ({v.Ms:F0} ms)" : $"{v.Region} no answer")));
            return r.Any(v => v.Ok);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            _log("Voice check could not run: " + e.GetBaseException().Message);
            return null;
        }
    }

    /// <summary>The planner's per-name choices, or null when the trial engine cannot run (then the plain plan is used).</summary>
    async Task<IReadOnlyList<HostChoice>?> ChooseMethodsAsync(RoutePlanner.Plan plan, DesyncRelay relay,
        WireGuard.WireGuardConfig? wg, string? wgIp, CancellationToken ct)
    {
        foreach (var canSpoof in new[] { true, false })
        {
            var ladder = HostPlanner.Ladder(plan.NotBlocked, canSpoof, hasTunnel: wg is not null);
            if (Settings.ForceMethod is { Length: > 0 } force)
            {
                ladder = ladder.Where(m => m.Kind.ToString().Equals(force, StringComparison.OrdinalIgnoreCase) || m.Desync == force).ToList();
                _log($"Method trial limited by ForceMethod={force}: {string.Join(", ", ladder.Select(m => m.Name))}");
                if (ladder.Count == 0) return null;
            }
            try
            {
                await using var trial = await TrialEngine.StartAsync(_engineBinDir, _runtimeDir, ladder, plan.DohServer, relay, wg, wgIp, _log, ct);
                return await HostPlanner.ChooseAsync(DiscordHosts.Critical, ladder, trial.CheckAsync, _log, ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                // Forged hellos can be unsupported on a system; without them the rest of the ladder still runs.
                _log($"Method trial could not run{(canSpoof ? " with forged hellos" : "")}: {e.GetBaseException().Message}");
            }
        }
        return null;
    }

    /// <summary>The WireGuard profile for per-name tunnel routes, when one is set and readable.</summary>
    async Task<(WireGuard.WireGuardConfig?, string?)> TryLoadTunnelAsync(RouteSettings s, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(s.WireGuardConfPath) || !File.Exists(s.WireGuardConfPath)) return (null, null);
        try
        {
            var wg = WireGuard.WireGuardConfig.Parse(await File.ReadAllTextAsync(s.WireGuardConfPath, ct));
            return (wg, await Orchestrator.ResolveEndpointAsync(wg.Peers[0].EndpointHost, ct));
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            _log("WireGuard profile not usable for tunnel routes: " + e.GetBaseException().Message);
            return (null, null);
        }
    }

    static async Task<Orchestrator> StartOrDisposeAsync(Orchestrator o, CancellationToken ct)
    {
        try { await o.StartAsync(ct); return o; }
        catch { await o.DisposeAsync(); throw; }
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
    static RouteSettings Clone(RouteSettings s) => JsonSerializer.Deserialize<RouteSettings>(JsonSerializer.Serialize(s))!;

    public async ValueTask DisposeAsync()
    {
        _network.Dispose();
        await DisableAsync(persist: false);
    }
}
