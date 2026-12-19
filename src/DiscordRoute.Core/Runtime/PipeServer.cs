using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace DiscordRoute.Core.Runtime;

/// <summary>
/// The service's end of the UI pipe: one JSON request line, one JSON response line per connection.
///
/// Every connection holds one pipe instance until it is answered, so three things keep instances free:
/// a client gets <see cref="RequestTimeout"/> to send its line (a client that connects and stalls, for
/// example a UI thread throttled behind a fullscreen game, is dropped instead of holding an instance
/// until the service stops); there is room for several UI requests at once; and the handler is expected
/// to answer status requests from memory. When instances still run out, the error is logged once per
/// burst, with a line when the pipe accepts again, not twice a second.
/// </summary>
public sealed class PipeServer(
    Func<NamedPipeServerStream> createInstance,
    Func<PipeRequest, CancellationToken, Task<PipeResponse>> handle,
    Action<string> log)
{
    /// <summary>Instances the service creates at most: room for the UI's own requests, a second UI session and a few stalled clients.</summary>
    public const int MaxInstances = 16;

    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromMilliseconds(500);

    readonly ErrorBurst _errors = new();

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = createInstance();
                await pipe.WaitForConnectionAsync(ct);
                if (_errors.Clear() is { } recovered) log(recovered);
                var conn = pipe; pipe = null;
                _ = Task.Run(() => HandleAsync(conn, ct), CancellationToken.None);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception e)
            {
                // Typically IOException "All pipe instances are busy": the loop must survive whatever it is.
                if (_errors.Report(e.Message) is { } first) log(first);
                try { await Task.Delay(RetryDelay, ct); } catch (OperationCanceledException) { break; }
            }
            finally { pipe?.Dispose(); }
        }
    }

    async Task HandleAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        await using var _ = pipe;
        try
        {
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            string? line;
            using (var read = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                read.CancelAfter(RequestTimeout);
                line = await reader.ReadLineAsync(read.Token);
            }
            if (line is null) return;
            var req = JsonSerializer.Deserialize<PipeRequest>(line);
            var resp = req is null ? new PipeResponse(false, "empty request") : await handle(req, ct);
            await writer.WriteLineAsync(JsonSerializer.Serialize(resp));
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or JsonException or ObjectDisposedException) { }
    }
}

/// <summary>
/// Collapses a run of identical errors into one log line, and reports how long it lasted once it is
/// over. A different error starts a new burst.
/// </summary>
public sealed class ErrorBurst(Func<DateTime>? now = null)
{
    readonly Func<DateTime> _now = now ?? (() => DateTime.UtcNow);
    readonly object _gate = new();
    string? _message;
    int _count;
    DateTime _since;

    /// <summary>The line to log for this error, or null when it repeats the current burst.</summary>
    public string? Report(string message)
    {
        lock (_gate)
        {
            if (_message == message) { _count++; return null; }
            var ended = _count > 1 ? $" (previous error repeated {_count} times)" : "";
            _message = message; _count = 1; _since = _now();
            return $"Pipe error: {message}{ended} Repeats are not logged until the pipe accepts again.";
        }
    }

    /// <summary>A line saying the burst is over (null when there was none).</summary>
    public string? Clear()
    {
        lock (_gate)
        {
            if (_message is null) return null;
            var line = $"Pipe accepting again after {_count} error{(_count == 1 ? "" : "s")} in {(_now() - _since).TotalSeconds:F0} s.";
            _message = null; _count = 0;
            return line;
        }
    }
}
