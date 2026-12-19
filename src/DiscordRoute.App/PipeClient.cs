using System.IO.Pipes;
using System.ServiceProcess;
using System.Text;
using System.Text.Json;
using DiscordRoute.Core.Runtime;

namespace DiscordRoute.App;

/// <summary>
/// UI side of the service pipe. Every call is a fresh connection: simple and robust across service restarts.
/// The steps after connecting run off the UI thread (ConfigureAwait(false)): the request goes out right
/// after the connect, even when the UI thread is busy or throttled behind a fullscreen game, so the
/// connection does not sit on a service pipe instance waiting for it.
/// </summary>
static class PipeClient
{
    public static async Task<PipeResponse?> SendAsync(PipeRequest req, int timeoutMs = 1500)
    {
        try
        {
            await using var pipe = new NamedPipeClientStream(".", AppPaths.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var cts = new CancellationTokenSource(timeoutMs);
            await pipe.ConnectAsync(cts.Token).ConfigureAwait(false);
            await using var w = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var r = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            await w.WriteLineAsync(JsonSerializer.Serialize(req)).ConfigureAwait(false);
            using var readCts = new CancellationTokenSource(req.Cmd is "disable" or "setSettings" ? 30000 : 5000);
            var line = await r.ReadLineAsync(readCts.Token).ConfigureAwait(false);
            return line is null ? null : JsonSerializer.Deserialize<PipeResponse>(line);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or System.TimeoutException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public static bool ServiceInstalled() =>
        ServiceController.GetServices().Any(s => s.ServiceName.Equals(AppPaths.ServiceName, StringComparison.OrdinalIgnoreCase));

    public static bool ServiceRunning()
    {
        try { using var sc = new ServiceController(AppPaths.ServiceName); return sc.Status == ServiceControllerStatus.Running; }
        catch (InvalidOperationException) { return false; }
    }
}
