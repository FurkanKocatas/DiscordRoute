using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using DiscordRoute.Core.Runtime;

namespace DiscordRoute.App;

/// <summary>
/// The Windows service (LocalSystem). Owns the engines and every system change; the UI talks to it
/// over a local named pipe, so the UI never needs administrator rights after installation.
/// </summary>
sealed class RouteWindowsService : ServiceBase
{
    RouteController? _controller;
    CancellationTokenSource? _cts;
    Task? _pipeTask;
    readonly object _logLock = new();

    public RouteWindowsService()
    {
        ServiceName = AppPaths.ServiceName;
        CanStop = true;
        CanShutdown = true;
    }

    protected override void OnStart(string[] args)
    {
        Directory.CreateDirectory(AppPaths.RuntimeDir);
        Log($"Service starting (v{typeof(RouteWindowsService).Assembly.GetName().Version}).");
        _controller = new RouteController(AppPaths.EngineBinDir, AppPaths.RuntimeDir, AppPaths.SettingsFile, Log);
        _cts = new CancellationTokenSource();
        _pipeTask = Task.Run(() => PipeLoopAsync(_cts.Token));
        _controller.OnServiceStart();
    }

    protected override void OnStop() => Shutdown("stop");
    protected override void OnShutdown() => Shutdown("system shutdown");

    void Shutdown(string why)
    {
        Log($"Service {why}: stopping engines.");
        RequestAdditionalTime(20000);
        _cts?.Cancel();
        try { _controller?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(20)); } catch (Exception e) { Log("Stop error: " + e.Message); }
        Log("Service stopped.");
    }

    Task PipeLoopAsync(CancellationToken ct)
    {
        // SYSTEM and Administrators: full. Signed-in users: read/write (status and on/off/settings commands).
        var sec = new PipeSecurity();
        sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));

        var server = new PipeServer(
            () => NamedPipeServerStreamAcl.Create(AppPaths.PipeName, PipeDirection.InOut, PipeServer.MaxInstances,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, sec),
            HandleAsync, Log);
        return server.RunAsync(ct);
    }

    async Task<PipeResponse> HandleAsync(PipeRequest req, CancellationToken ct)
    {
        switch (req.Cmd)
        {
            case "status": return new(true, Status: _controller!.Status);
            case "enable": _controller!.Enable(); Log("Turned on by user."); return new(true, Status: _controller.Status);
            case "disable": await _controller!.DisableAsync(); Log("Turned off by user."); return new(true, Status: _controller.Status);
            case "getSettings": return new(true, Settings: _controller!.Settings);
            case "diag": return new(true, Error: _controller!.Diagnostics());
            case "setSettings" when req.Settings is not null:
                await _controller!.UpdateSettingsAsync(req.Settings); return new(true, Settings: _controller.Settings);
            default: return new(false, "unknown command");
        }
    }

    void Log(string msg)
    {
        lock (_logLock)
        {
            try
            {
                var fi = new FileInfo(AppPaths.ServiceLog);
                if (fi.Exists && fi.Length > 5 * 1024 * 1024) File.Move(fi.FullName, fi.FullName + ".1", overwrite: true);
                File.AppendAllText(AppPaths.ServiceLog, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {msg}{Environment.NewLine}");
            }
            catch { }
        }
    }
}
