using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using DiscordRoute.Core.Discord;
using DiscordRoute.Core.Engines;
using DiscordRoute.Core.Health;
using DiscordRoute.Core.WireGuard;

namespace DiscordRoute.Core.Runtime;

public sealed record RunOptions(
    RouteMode Mode,
    string EngineBinDir,          // engines/bin (sing-box\, proxifyre\)
    string RuntimeDir,            // generated configs, logs, state.json
    string? WireGuardConfPath = null,
    bool CaptureUdp = true,       // Dpi mode on Kablonet: voice UDP is not filtered, so TCP-only capture keeps voice native
    bool FragmentAllTls = false,
    IReadOnlyList<string>? ExtraCapturePaths = null,   // e.g. the verify probe folder
    bool StartProxiFyre = true,   // false = sing-box only (no driver, no elevation): engine self-test
    bool Unelevated = false,      // ProxiFyre --allow-not-admin: same-user processes only (PoC / tests)
    bool ProxiFyreAsService = false, // DiscordRoute runs as a service: drive ProxiFyreService through SCM
    TimeSpan? SampleInterval = null,
    bool StrongFragment = false,  // Dpi mode: TLS records also split across TCP segments
    string? DnsListen = null,     // serve Discord DNS on this loopback IP (NRPT fix)
    string? SpoofSni = null,      // Dpi mode: forged ClientHello first (tls_spoof)
    string? SpoofMethod = null,
    string DohServer = "1.1.1.1",
    IReadOnlyList<HostRoute>? HostRoutes = null,  // Dpi mode: per-name methods from the planner
    BypassMethod? DefaultMethod = null,           // Dpi mode: method for the rest of Discord
    Desync.DesyncRelay? Relay = null,             // needed when a method is a desync strategy
    bool UdpViaTunnel = false);                   // Dpi mode: voice UDP through the WireGuard profile (needs CaptureUdp)

/// <summary>Written while running so unelevated tools (verify, tray later) can find the session.</summary>
public sealed record SessionState(
    int SupervisorPid, string Mode, int SocksPort, string SocksUser, string SocksPassword,
    int ClashPort, string ClashSecret, int? SingBoxPid, int? ProxiFyrePid, string[] CapturePaths,
    bool CaptureUdp, DateTimeOffset StartedAt);

/// <summary>
/// PoC supervisor: generates configs, runs sing-box then ProxiFyre inside a kill-on-close job,
/// restarts a dead engine with backoff, samples health, and tears down in reverse order.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class Orchestrator : IAsyncDisposable
{
    readonly RunOptions _o;
    readonly Action<string> _out;
    readonly JobObject _job = new();
    IEngine? _singBox, _proxiFyre;
    HealthMonitor? _health;
    SessionState? _state;
    StreamWriter? _engineLog;
    readonly object _logLock = new();
    int _failStreak, _disposed;
    readonly SemaphoreSlim _wake = new(0); // released when an engine exits: restart without waiting for the next sample

    public Orchestrator(RunOptions o, Action<string> output) { _o = o; _out = output; }

    public string StatePath => Path.Combine(_o.RuntimeDir, "state.json");
    public SessionState? State => _state;

    public async Task StartAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(_o.RuntimeDir);
        // Shared: the log can be read or zipped while routing runs, and a writer that was somehow not
        // closed cannot block the next start ("being used by another process").
        _engineLog = new StreamWriter(new FileStream(Path.Combine(_o.RuntimeDir, "engines.log"),
            FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) { AutoFlush = true };

        var installs = DiscordLocator.FindInstalls().Where(i => !i.Uninstalled).ToList();
        // Every flavor's folder, SquirrelTemp and the installers are captured whether or not Discord is
        // installed yet, so a fresh install can download Discord through the bypass.
        var capture = DiscordLocator.CaptureTargets().Concat(_o.ExtraCapturePaths ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (installs.Count == 0) _out("Discord is not installed yet: its installer and first update are routed too.");
        foreach (var i in installs) _out($"Discord: {i.Flavor} {i.CurrentVersion} at {i.Root}");

        int socksPort = FreePort(), clashPort = FreePort();
        string user = "dr-" + Token(6), pass = Token(24), secret = Token(24);

        WireGuardConfig? wg = null; string? wgIp = null;
        bool tunnelUsed = _o.UdpViaTunnel || (_o.HostRoutes ?? []).Any(h => h.Method.Kind == MethodKind.Tunnel) || _o.DefaultMethod?.Kind == MethodKind.Tunnel;
        if (_o.Mode == RouteMode.WireGuard || tunnelUsed)
        {
            if (_o.WireGuardConfPath is null) throw new ArgumentException("--wg <file.conf> is required in wireguard mode");
            wg = WireGuardConfig.Parse(await File.ReadAllTextAsync(_o.WireGuardConfPath, ct));
            foreach (var k in wg.IgnoredKeys) _out($"WireGuard: ignoring {k} (not used by a userspace engine)");
            wgIp = await ResolveEndpointAsync(wg.Peers[0].EndpointHost, ct);
            _out($"WireGuard: peer {wg.Peers[0].EndpointHost} -> {wgIp}:{wg.Peers[0].EndpointPort}");
        }

        var sbDir = Path.Combine(_o.EngineBinDir, "sing-box");
        var sbExe = Path.Combine(sbDir, "sing-box.exe");
        var sbConfig = Path.Combine(_o.RuntimeDir, "sing-box.json");
        await File.WriteAllTextAsync(sbConfig, SingBoxConfig.Build(new SingBoxConfig.Options(
            _o.Mode, socksPort, user, pass, clashPort, secret, Path.Combine(_o.RuntimeDir, "sing-box.log"),
            wg, wgIp, _o.FragmentAllTls, StrongFragment: _o.StrongFragment, DnsListen: _o.DnsListen,
            SpoofSni: _o.SpoofSni, SpoofMethod: _o.SpoofMethod, DohServer: _o.DohServer,
            HostRoutes: _o.HostRoutes, DefaultMethod: _o.DefaultMethod, RelayPort: _o.Relay?.Port ?? 0, RelayPassword: _o.Relay?.Password,
            UdpViaTunnel: _o.UdpViaTunnel)), ct);

        await CheckSingBoxConfigAsync(sbExe, sbConfig, ct);
        _singBox = new EngineProcess("sing-box", sbExe, ["run", "-c", sbConfig, "-D", _o.RuntimeDir], _o.RuntimeDir, _job, LogEngine);
        _singBox.Exited += _ => _wake.Release();
        _singBox.Start();
        await WaitForPortAsync(socksPort, TimeSpan.FromSeconds(10), ct);
        _out($"sing-box: pid {_singBox.Pid}, SOCKS 127.0.0.1:{socksPort}, mode {_o.Mode}");

        if (_o.StartProxiFyre)
        {
            var pfDir = Path.Combine(_o.EngineBinDir, "proxifyre");
            var pfExe = Path.Combine(pfDir, "ProxiFyre.exe");
            if (!File.Exists(pfExe)) throw new FileNotFoundException("ProxiFyre not fetched", pfExe);
            ServiceEngine? svc = null;
            if (_o.ProxiFyreAsService)
            {
                if (!ServiceEngine.IsInstalled("ProxiFyreService")) throw new InvalidOperationException("ProxiFyreService is not installed (run the DiscordRoute installer)");
                svc = new ServiceEngine("proxifyre", "ProxiFyreService", pfExe);
                svc.Stop(TimeSpan.FromSeconds(15)); // it reads app-config.json only at start
            }
            await File.WriteAllTextAsync(Path.Combine(pfDir, "app-config.json"), ProxiFyreConfig.Build(
                new ProxiFyreConfig.Rule(capture, socksPort, user, pass, Tcp: true, Udp: _o.CaptureUdp),
                excludes: [sbExe, Environment.ProcessPath ?? "discordroute.exe"]), ct);
            _proxiFyre = svc ?? (IEngine)new EngineProcess("proxifyre", pfExe, _o.Unelevated ? ["--allow-not-admin"] : [], pfDir, _job, LogEngine);
            _proxiFyre.Exited += _ => _wake.Release();
            _proxiFyre.Start();
            await Task.Delay(1500, ct);
            if (!_proxiFyre.Running) throw new InvalidOperationException($"ProxiFyre exited with code {_proxiFyre.ExitCode}; see {Path.Combine(_o.RuntimeDir, "engines.log")}");
            _out($"ProxiFyre: pid {_proxiFyre.Pid}, capturing {(_o.CaptureUdp ? "TCP+UDP" : "TCP only")} for: {string.Join(", ", capture)}");
        }

        _health = new HealthMonitor(socksPort, user, pass, clashPort, secret, throughTunnel: _o.Mode == RouteMode.WireGuard);
        _state = new SessionState(Environment.ProcessId, _o.Mode.ToString(), socksPort, user, pass, clashPort, secret,
            _singBox.Pid, _proxiFyre?.Pid, capture, _o.CaptureUdp, DateTimeOffset.Now);
        await File.WriteAllTextAsync(StatePath, JsonSerializer.Serialize(_state, new JsonSerializerOptions { WriteIndented = true }), ct);
    }

    /// <summary>One health sample right after start: used to verify a bypass variant actually reaches Discord.</summary>
    public Task<HealthSample> ProbeOnceAsync(CancellationToken ct) => _health!.SampleAsync(EngineUsage, udpProbes: 1, ct);

    /// <summary>Whether the hosts Discord needs to start answer through this engine.</summary>
    public Task<HostCheck[]> CheckStartupHostsAsync(CancellationToken ct) => _health!.CheckHostsAsync(HealthMonitor.StartupUrls, ct);

    /// <summary>Whether every name Discord needs answers through this engine (after a per-name plan).</summary>
    public Task<HostCheck[]> CheckCriticalHostsAsync(CancellationToken ct) =>
        _health!.CheckHostsAsync(DiscordHosts.Critical.Select(DiscordHosts.Url).ToList(), ct);

    /// <summary>Runs until cancelled: health samples, engine restart with backoff, tunnel re-handshake on repeated failure.</summary>
    public async Task MonitorAsync(Action<HealthSample> onSample, CancellationToken ct)
    {
        var interval = _o.SampleInterval ?? TimeSpan.FromSeconds(5);
        var backoff = TimeSpan.FromSeconds(1);
        while (!ct.IsCancellationRequested)
        {
            foreach (var e in new[] { _singBox, _proxiFyre })
            {
                if (e is null || e.Running) continue;
                _out($"{e.Name} exited (code {e.ExitCode}); restarting in {backoff.TotalSeconds:F0}s");
                await Task.Delay(backoff, ct);
                e.Start();
                backoff = TimeSpan.FromSeconds(Math.Min(30, backoff.TotalSeconds * 2));
            }

            var s = await _health!.SampleAsync(EngineUsage, udpProbes: 5, ct);
            onSample(s);
            await File.AppendAllTextAsync(Path.Combine(_o.RuntimeDir, "stats.jsonl"), JsonSerializer.Serialize(s) + "\n", ct);

            if (s.TcpOk) { _failStreak = 0; backoff = TimeSpan.FromSeconds(1); }
            else if (++_failStreak >= 3 && _o.Mode == RouteMode.WireGuard)
            {
                // A WireGuard peer that stopped answering usually recovers with a fresh handshake.
                _out("3 failed probes in a row: restarting sing-box for a fresh WireGuard handshake");
                _singBox!.Stop(TimeSpan.FromSeconds(3));
                _singBox.Start();
                _failStreak = 0;
            }
            await _wake.WaitAsync(interval, ct);
        }
    }


    (double, double) EngineUsage()
    {
        double cpu = 0, mem = 0;
        foreach (var e in new[] { _singBox, _proxiFyre })
        {
            if (e is null) continue;
            var (c, m) = e.Sample();
            cpu += c; mem += m;
        }
        return (Math.Round(cpu, 2), Math.Round(mem, 1));
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        // Capture off first so no Discord packet is redirected to a dead proxy, then the proxy.
        // Every step runs even when an earlier one throws (ProxiFyreService refusing to stop, say):
        // a skipped step would orphan sing-box or keep engines.log open, and every later start fails.
        Step("ProxiFyre", () => _proxiFyre?.Dispose());
        Step("sing-box", () => _singBox?.Dispose());
        Step("health monitor", () => _health?.Dispose());
        Step("job", () => _job.Dispose());
        try { File.Delete(StatePath); } catch { }
        StreamWriter? log;
        lock (_logLock) { log = _engineLog; _engineLog = null; } // late engine output must not hit a closed writer
        if (log is not null) { try { await log.DisposeAsync(); } catch (IOException) { } }
        _out("Stopped: ProxiFyre and sing-box terminated, session state removed.");
    }

    void Step(string what, Action stop)
    {
        try { stop(); }
        catch (Exception e) { _out($"Stopping {what} failed: {e.GetBaseException().Message}"); }
    }

    void LogEngine(string name, string line)
    {
        lock (_logLock)
        {
            try { _engineLog?.WriteLine($"{DateTime.Now:HH:mm:ss.fff} [{name}] {line}"); }
            catch (IOException) { } // disk full or similar: the engine keeps running without its log
        }
    }

    internal static async Task CheckSingBoxConfigAsync(string exe, string config, CancellationToken ct)
    {
        if (!File.Exists(exe)) throw new FileNotFoundException("sing-box not fetched", exe);
        var psi = new System.Diagnostics.ProcessStartInfo(exe) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        psi.ArgumentList.Add("check"); psi.ArgumentList.Add("-c"); psi.ArgumentList.Add(config);
        using var p = System.Diagnostics.Process.Start(psi)!;
        var err = await p.StandardError.ReadToEndAsync(ct) + await p.StandardOutput.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        if (p.ExitCode != 0) throw new InvalidDataException("sing-box check failed: " + err.Trim());
    }

    internal static async Task<string> ResolveEndpointAsync(string host, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var ip)) return ip.ToString();
        var addrs = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct);
        return addrs.FirstOrDefault()?.ToString() ?? throw new InvalidOperationException($"cannot resolve {host}");
    }

    internal static async Task WaitForPortAsync(int port, TimeSpan timeout, CancellationToken ct)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            try { using var c = new TcpClient(); await c.ConnectAsync(IPAddress.Loopback, port, ct); return; }
            catch (SocketException) { await Task.Delay(150, ct); }
        }
        throw new TimeoutException($"sing-box did not open 127.0.0.1:{port}");
    }

    internal static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    internal static string Token(int bytes) => Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant()[..Math.Min(bytes * 2, 48)];
}
