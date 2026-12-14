using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using static DiscordRoute.Core.Native;

namespace DiscordRoute.Core.Engines;

/// <summary>
/// Kill-on-close job object. Every engine child is assigned to it, so if the supervisor dies
/// (crash, kill, power-loss restart of the service) Windows terminates the engines too and no
/// orphan keeps capturing traffic.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class JobObject : IDisposable
{
    readonly IntPtr _handle;

    public JobObject()
    {
        _handle = CreateJobObject(IntPtr.Zero, null);
        if (_handle == IntPtr.Zero) throw new Win32Exception();
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        if (!SetInformationJobObject(_handle, JobObjectExtendedLimitInformation, ref info, Marshal.SizeOf(info)))
            throw new Win32Exception();
    }

    public void Add(Process p)
    {
        if (!AssignProcessToJobObject(_handle, p.Handle)) throw new Win32Exception();
    }

    public void Dispose() => CloseHandle(_handle);
}

/// <summary>A supervised engine child (sing-box, ProxiFyre) with captured output and resource sampling.</summary>
[SupportedOSPlatform("windows")]
public sealed class EngineProcess : IEngine
{
    readonly ProcessStartInfo _psi;
    readonly JobObject _job;
    readonly Action<string, string> _log;
    Process? _p;
    TimeSpan _lastCpu;
    DateTime _lastSample;

    public string Name { get; }
    public bool Running => _p is { HasExited: false };
    public int? Pid => Running ? _p!.Id : null;
    public int? ExitCode => _p is { HasExited: true } ? _p.ExitCode : null;
    public event Action<int>? Exited;

    public EngineProcess(string name, string exe, IEnumerable<string> args, string workDir, JobObject job, Action<string, string> log)
    {
        Name = name;
        _job = job;
        _log = log;
        _psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = workDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,  // lets us close stdin; some console apps exit on EOF
            CreateNoWindow = true,
        };
        foreach (var a in args) _psi.ArgumentList.Add(a);
    }

    public void Start()
    {
        _p?.Dispose();
        _p = new Process { StartInfo = _psi, EnableRaisingEvents = true };
        _p.OutputDataReceived += (_, e) => { if (e.Data is not null) _log(Name, e.Data); };
        _p.ErrorDataReceived += (_, e) => { if (e.Data is not null) _log(Name, e.Data); };
        var proc = _p;
        proc.Exited += (_, _) => Exited?.Invoke(proc.ExitCode);
        if (!_p.Start()) throw new InvalidOperationException($"{Name} did not start");
        _job.Add(_p);
        _p.BeginOutputReadLine();
        _p.BeginErrorReadLine();
        _lastCpu = TimeSpan.Zero;
        _lastSample = DateTime.UtcNow;
    }

    /// <summary>Stop: no graceful console signal is needed for these engines (no persistent state), so kill the tree and wait.</summary>
    public void Stop(TimeSpan timeout)
    {
        if (_p is null || _p.HasExited) return;
        try { _p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        _p.WaitForExit((int)timeout.TotalMilliseconds);
    }

    /// <summary>CPU percent of one logical core since last sample, and private memory in MB.</summary>
    public (double CpuPercent, double PrivateMb) Sample()
    {
        if (_p is null || _p.HasExited) return (0, 0);
        _p.Refresh();
        var now = DateTime.UtcNow;
        var cpu = _p.TotalProcessorTime;
        var cpuPct = (cpu - _lastCpu).TotalMilliseconds / Math.Max(1, (now - _lastSample).TotalMilliseconds) * 100 / Environment.ProcessorCount;
        _lastCpu = cpu;
        _lastSample = now;
        return (Math.Round(cpuPct, 2), Math.Round(_p.PrivateMemorySize64 / 1048576.0, 1));
    }

    public void Dispose()
    {
        Stop(TimeSpan.FromSeconds(3));
        _p?.Dispose();
    }
}
