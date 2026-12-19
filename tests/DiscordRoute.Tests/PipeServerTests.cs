using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using DiscordRoute.Core.Runtime;

namespace DiscordRoute.Tests;

/// <summary>
/// The service pipe (v0.3.4 field log: "Pipe error: All pipe instances are busy." twice every ~15 s for
/// a whole game): stalled clients must not hold instances, overlapping requests must fit, and a burst
/// of errors must be one log line.
/// </summary>
public class PipeServerTests
{
    sealed class Harness : IAsyncDisposable
    {
        readonly CancellationTokenSource _cts = new();
        readonly Task _run;
        public readonly string Name = "dr-test-" + Guid.NewGuid().ToString("N");
        public readonly List<string> Log = [];

        public Harness(int maxInstances, TimeSpan requestTimeout, TimeSpan? handlerDelay = null)
        {
            var server = new PipeServer(
                () => new NamedPipeServerStream(Name, PipeDirection.InOut, maxInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous),
                async (req, ct) =>
                {
                    if (handlerDelay is { } d) await Task.Delay(d, ct);
                    return new PipeResponse(true, Error: req.Cmd);
                },
                line => { lock (Log) Log.Add(line); })
            { RequestTimeout = requestTimeout, RetryDelay = TimeSpan.FromMilliseconds(50) };
            _run = server.RunAsync(_cts.Token);
        }

        public async Task<PipeResponse?> SendAsync(string cmd, int connectTimeoutMs = 3000)
        {
            await using var pipe = new NamedPipeClientStream(".", Name, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var cts = new CancellationTokenSource(connectTimeoutMs);
            await pipe.ConnectAsync(cts.Token);
            await using var w = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var r = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            await w.WriteLineAsync(JsonSerializer.Serialize(new PipeRequest(cmd)));
            using var read = new CancellationTokenSource(5000);
            var line = await r.ReadLineAsync(read.Token);
            return line is null ? null : JsonSerializer.Deserialize<PipeResponse>(line);
        }

        public string[] Lines() { lock (Log) return Log.ToArray(); }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            try { await _run.WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception) { }
        }
    }

    [WindowsFact, SupportedOSPlatform("windows")]
    public async Task A_request_gets_its_answer()
    {
        await using var h = new Harness(4, TimeSpan.FromSeconds(5));
        var resp = await h.SendAsync("status");
        Assert.True(resp!.Ok);
        Assert.Equal("status", resp.Error);
        Assert.Empty(h.Lines());
    }

    [WindowsFact, SupportedOSPlatform("windows")]
    public async Task Clients_that_connect_and_stall_are_dropped_and_the_busy_error_is_logged_once()
    {
        await using var h = new Harness(3, TimeSpan.FromMilliseconds(400));
        // Three clients take every instance and never send their line (what a throttled UI thread did).
        var stalled = new List<NamedPipeClientStream>();
        for (int i = 0; i < 3; i++)
        {
            var c = new NamedPipeClientStream(".", h.Name, PipeDirection.InOut, PipeOptions.Asynchronous);
            await c.ConnectAsync(3000);
            stalled.Add(c);
        }
        await Task.Delay(250);   // the server loop meanwhile finds no free instance, many times
        var resp = await h.SendAsync("status");
        Assert.True(resp!.Ok);
        foreach (var c in stalled) await c.DisposeAsync();

        var lines = h.Lines();
        Assert.Single(lines, l => l.StartsWith("Pipe error:", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("Pipe error: All pipe instances are busy.", StringComparison.Ordinal));
        Assert.Single(lines, l => l.StartsWith("Pipe accepting again after", StringComparison.Ordinal));
    }

    [WindowsFact, SupportedOSPlatform("windows")]
    public async Task Overlapping_requests_from_two_windows_fit_without_errors()
    {
        await using var h = new Harness(PipeServer.MaxInstances, TimeSpan.FromSeconds(5), handlerDelay: TimeSpan.FromMilliseconds(150));
        var all = await Task.WhenAll(Enumerable.Range(0, 12).Select(i => h.SendAsync("status")));
        Assert.All(all, r => Assert.True(r!.Ok));
        Assert.Empty(h.Lines());
    }

    [Fact]
    public void A_run_of_the_same_error_is_one_line_and_its_end_says_how_long()
    {
        var t = new DateTime(2026, 12, 20, 0, 25, 4, DateTimeKind.Utc);
        var burst = new ErrorBurst(() => t);
        Assert.Null(burst.Clear());
        Assert.StartsWith("Pipe error: All pipe instances are busy.", burst.Report("All pipe instances are busy."));
        Assert.Null(burst.Report("All pipe instances are busy."));
        Assert.Null(burst.Report("All pipe instances are busy."));
        t = t.AddSeconds(42);
        Assert.Equal("Pipe accepting again after 3 errors in 42 s.", burst.Clear());
        Assert.Null(burst.Clear());

        Assert.NotNull(burst.Report("A"));
        Assert.Null(burst.Report("A"));
        Assert.Contains("(previous error repeated 2 times)", burst.Report("B"));
    }
}
