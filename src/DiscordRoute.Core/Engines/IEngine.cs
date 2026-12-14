namespace DiscordRoute.Core.Engines;

/// <summary>A supervised engine: a child process (sing-box, ProxiFyre console) or a Windows service (ProxiFyreService).</summary>
public interface IEngine : IDisposable
{
    string Name { get; }
    bool Running { get; }
    int? Pid { get; }
    int? ExitCode { get; }
    event Action<int>? Exited;
    void Start();
    void Stop(TimeSpan timeout);
    (double CpuPercent, double PrivateMb) Sample();
}
