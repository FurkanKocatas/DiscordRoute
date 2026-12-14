using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using DiscordRoute.Core.Engines;
using DiscordRoute.Core.Health;

namespace DiscordRoute.Mac;

/// <summary>
/// One sing-box run with the Discord-only TUN. It stays in the daemon's process group: if the daemon
/// dies, launchd kills the whole group (no AbandonProcessGroup), and the utun and its routes vanish
/// with sing-box. A pid file lets a restarted daemon clean up after a daemon started by hand.
/// </summary>
sealed class SingBoxEngine : IDisposable
{
    static readonly string PidFile = Path.Combine(MacPaths.Runtime, "sing-box.pid");

    readonly ProcessStartInfo _psi;
    readonly int _socksPort;
    Process? _p;
    TimeSpan _lastCpu;
    DateTime _lastSample;

    public HealthMonitor Health { get; }
    public string ConfigPath { get; }
    public event Action? Exited;

    SingBoxEngine(string configPath, int socksPort, HealthMonitor health)
    {
        ConfigPath = configPath;
        _socksPort = socksPort;
        Health = health;
        _psi = new ProcessStartInfo(MacPaths.SingBox) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = MacPaths.Runtime };
        foreach (var a in new[] { "run", "-c", configPath, "-D", MacPaths.Runtime }) _psi.ArgumentList.Add(a);
    }

    /// <summary>Writes a config with fresh SOCKS credentials and ports, checks it with sing-box, and returns a stopped engine.</summary>
    public static async Task<SingBoxEngine> CreateAsync(SingBoxConfig.Options template, CancellationToken ct)
    {
        Directory.CreateDirectory(MacPaths.Runtime);
        int socksPort = FreePort(), clashPort = FreePort();
        string user = "dr-" + Token(6), pass = Token(24), secret = Token(24);
        var config = Path.Combine(MacPaths.Runtime, "sing-box.json");
        await File.WriteAllTextAsync(config, SingBoxConfig.Build(template with
        {
            SocksPort = socksPort, SocksUser = user, SocksPassword = pass, ClashApiPort = clashPort, ClashApiSecret = secret,
            LogPath = Path.Combine(MacPaths.Runtime, "sing-box.log"),
        }), ct);
        File.SetUnixFileMode(config, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var (code, output) = Native.Run(MacPaths.SingBox, "check", "-c", config);
        if (code != 0) throw new InvalidDataException("sing-box check failed: " + output);
        return new SingBoxEngine(config, socksPort, new HealthMonitor(socksPort, user, pass, clashPort, secret, throughTunnel: template.Mode == RouteMode.WireGuard));
    }

    public bool Running => _p is { HasExited: false };
    public int? ExitCode => _p is { HasExited: true } ? _p.ExitCode : null;

    public void Start()
    {
        _p?.Dispose();
        _p = new Process { StartInfo = _psi, EnableRaisingEvents = true };
        _p.OutputDataReceived += (_, e) => { if (e.Data is not null) Log.Write("[sing-box] " + e.Data); };
        _p.ErrorDataReceived += (_, e) => { if (e.Data is not null) Log.Write("[sing-box] " + e.Data); };
        _p.Exited += (_, _) => Exited?.Invoke();
        if (!_p.Start()) throw new InvalidOperationException("sing-box did not start");
        _p.BeginOutputReadLine();
        _p.BeginErrorReadLine();
        File.WriteAllText(PidFile, _p.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        _lastCpu = TimeSpan.Zero;
        _lastSample = DateTime.UtcNow;
    }

    /// <summary>Waits until the TUN is up (the SOCKS inbound listens once sing-box has started everything).</summary>
    public async Task WaitReadyAsync(CancellationToken ct)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        var port = _socksPort;
        while (DateTime.UtcNow < until)
        {
            if (!Running) throw new InvalidOperationException($"sing-box exited with code {ExitCode}; see {Path.Combine(MacPaths.Runtime, "sing-box.log")}");
            try { using var c = new TcpClient(); await c.ConnectAsync(IPAddress.Loopback, port, ct); return; }
            catch (SocketException) { await Task.Delay(150, ct); }
        }
        throw new TimeoutException("sing-box did not start within 15 s");
    }

    /// <summary>SIGTERM first (sing-box removes its routes itself), SIGKILL after the timeout.</summary>
    public void Stop(TimeSpan timeout)
    {
        if (_p is null || _p.HasExited) { TryDeletePid(); return; }
        Native.kill(_p.Id, Native.SIGTERM);
        if (!_p.WaitForExit((int)timeout.TotalMilliseconds))
        {
            try { _p.Kill(); } catch (InvalidOperationException) { }
            _p.WaitForExit(3000);
        }
        TryDeletePid();
    }

    /// <summary>CPU percent of the whole machine since the last sample and resident memory in MB (same scale as Windows).</summary>
    public (double CpuPercent, double MemMb) Sample()
    {
        if (_p is null || _p.HasExited) return (0, 0);
        _p.Refresh();
        var now = DateTime.UtcNow;
        var cpu = _p.TotalProcessorTime;
        var pct = (cpu - _lastCpu).TotalMilliseconds / Math.Max(1, (now - _lastSample).TotalMilliseconds) * 100 / Environment.ProcessorCount;
        _lastCpu = cpu;
        _lastSample = now;
        return (Math.Round(pct, 2), Math.Round(_p.WorkingSet64 / 1048576.0, 1));
    }

    public void Dispose()
    {
        Stop(TimeSpan.FromSeconds(5));
        Health.Dispose();
        _p?.Dispose();
    }

    /// <summary>Kills a sing-box left by an earlier daemon (pid file plus name check), so a fresh start owns the TUN.</summary>
    public static void KillLeftover()
    {
        try
        {
            if (!File.Exists(PidFile)) return;
            if (int.TryParse(File.ReadAllText(PidFile).Trim(), out var pid))
            {
                try
                {
                    using var p = Process.GetProcessById(pid);
                    if (p.ProcessName == "sing-box")
                    {
                        Log.Write($"Stopping sing-box left from an earlier run (pid {pid}).");
                        Native.kill(pid, Native.SIGTERM);
                        if (!p.WaitForExit(5000)) p.Kill();
                    }
                }
                catch (ArgumentException) { }   // no such process
            }
            TryDeletePid();
        }
        catch (Exception e) when (e is IOException or InvalidOperationException) { Log.Write("Leftover check: " + e.Message); }
    }

    static void TryDeletePid() { try { File.Delete(PidFile); } catch (IOException) { } }

    static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    static string Token(int bytes) => Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();
}
