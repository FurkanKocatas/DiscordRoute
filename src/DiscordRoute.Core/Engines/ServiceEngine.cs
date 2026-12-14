using System.Diagnostics;
using System.Runtime.Versioning;
using System.ServiceProcess;

namespace DiscordRoute.Core.Engines;

/// <summary>
/// ProxiFyre registered as its own Windows service (ProxiFyre.exe install -> "ProxiFyreService").
/// Used when DiscordRoute itself runs as a service: ProxiFyre is a Topshelf app, and a Topshelf
/// process started from session 0 tries to run as a service and fails, so it cannot be a plain child.
/// SCM stop is a clean shutdown; if DiscordRoute crashes, ProxiFyre keeps redirecting Discord to a
/// SOCKS port that died with us, so Discord fails closed until SCM restarts DiscordRoute.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ServiceEngine(string name, string serviceName, string exePath) : IEngine
{
    TimeSpan _lastCpu;
    DateTime _lastSample = DateTime.UtcNow;
    bool _wasRunning;

    public string Name { get; } = name;
    public event Action<int>? Exited;

    public bool Running
    {
        get
        {
            var running = Status() == ServiceControllerStatus.Running;
            if (_wasRunning && !running) Exited?.Invoke(-1);
            _wasRunning = running;
            return running;
        }
    }

    public int? Pid => FindProcess()?.Id;
    public int? ExitCode => null;

    public static bool IsInstalled(string serviceName) =>
        ServiceController.GetServices().Any(s => s.ServiceName.Equals(serviceName, StringComparison.OrdinalIgnoreCase));

    public void Start()
    {
        using var sc = new ServiceController(serviceName);
        if (sc.Status is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending) { _wasRunning = true; return; }
        if (sc.Status == ServiceControllerStatus.StopPending) sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(15));
        sc.Start();
        sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(20));
        _wasRunning = true;
    }

    public void Stop(TimeSpan timeout)
    {
        _wasRunning = false;
        using var sc = new ServiceController(serviceName);
        sc.Refresh();
        if (sc.Status is ServiceControllerStatus.Stopped or ServiceControllerStatus.StopPending) return;
        sc.Stop();
        try { sc.WaitForStatus(ServiceControllerStatus.Stopped, timeout); }
        catch (System.ServiceProcess.TimeoutException) { FindProcess()?.Kill(); }
    }

    public (double CpuPercent, double PrivateMb) Sample()
    {
        using var p = FindProcess();
        if (p is null) return (0, 0);
        var now = DateTime.UtcNow;
        var cpu = p.TotalProcessorTime;
        var pct = _lastCpu == TimeSpan.Zero ? 0
            : (cpu - _lastCpu).TotalMilliseconds / Math.Max(1, (now - _lastSample).TotalMilliseconds) * 100 / Environment.ProcessorCount;
        _lastCpu = cpu; _lastSample = now;
        return (Math.Round(pct, 2), Math.Round(p.PrivateMemorySize64 / 1048576.0, 1));
    }

    ServiceControllerStatus? Status()
    {
        try { using var sc = new ServiceController(serviceName); return sc.Status; }
        catch (InvalidOperationException) { return null; }
    }

    Process? FindProcess()
    {
        foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exePath)))
        {
            try { if (string.Equals(p.MainModule?.FileName, exePath, StringComparison.OrdinalIgnoreCase)) return p; }
            catch { }
            p.Dispose();
        }
        return null;
    }

    public void Dispose() => Stop(TimeSpan.FromSeconds(15));
}
