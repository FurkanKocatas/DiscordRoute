using System.Diagnostics;
using System.Net;
using System.Runtime.Versioning;
using DiscordRoute.Core.Desync;
using DiscordRoute.Core.Engines;
using DiscordRoute.Core.Health;
using DiscordRoute.Core.WireGuard;

namespace DiscordRoute.Core.Runtime;

/// <summary>
/// A sing-box with one SOCKS inbound per method (<see cref="SingBoxConfig.BuildTrial"/>), started without
/// ProxiFyre for the few seconds the planner needs: Discord's own traffic is not touched while methods are
/// tried, and every method, sing-box's and the relay's, is tried on the path it will run on.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class TrialEngine : IAsyncDisposable
{
    readonly JobObject _job = new();
    readonly List<HttpClient> _clients = [];
    EngineProcess? _process;

    TrialEngine() { }

    public static async Task<TrialEngine> StartAsync(string engineBinDir, string runtimeDir, IReadOnlyList<BypassMethod> methods,
        string dohServer, DesyncRelay? relay, WireGuardConfig? wg, string? wgEndpointIp, Action<string> log, CancellationToken ct)
    {
        var t = new TrialEngine();
        try
        {
            string user = "trial-" + Orchestrator.Token(4), pass = Orchestrator.Token(16);
            var ports = methods.Select(_ => Orchestrator.FreePort()).ToArray();
            var config = Path.Combine(runtimeDir, "sing-box-trial.json");
            Directory.CreateDirectory(runtimeDir);
            await File.WriteAllTextAsync(config, SingBoxConfig.BuildTrial(new SingBoxConfig.TrialOptions(
                methods.Select((m, i) => (ports[i], m)).ToList(), user, pass, Path.Combine(runtimeDir, "sing-box-trial.log"),
                dohServer, relay?.Port ?? 0, relay?.Password, wg, wgEndpointIp)), ct);

            var exe = Path.Combine(engineBinDir, "sing-box", "sing-box.exe");
            await Orchestrator.CheckSingBoxConfigAsync(exe, config, ct);
            t._process = new EngineProcess("sing-box-trial", exe, ["run", "-c", config, "-D", runtimeDir], runtimeDir, t._job, (_, _) => { });
            t._process.Start();
            foreach (var p in ports) await Orchestrator.WaitForPortAsync(p, TimeSpan.FromSeconds(10), ct);
            foreach (var p in ports)
                t._clients.Add(new HttpClient(new SocketsHttpHandler
                {
                    Proxy = new WebProxy($"socks5://127.0.0.1:{p}") { Credentials = new NetworkCredential(user, pass) },
                    UseProxy = true,
                    ConnectTimeout = TimeSpan.FromSeconds(6),
                    PooledConnectionLifetime = TimeSpan.Zero,
                })
                { Timeout = TimeSpan.FromSeconds(7) });
            return t;
        }
        catch
        {
            await t.DisposeAsync();
            throw;
        }
    }

    /// <summary>Fetches the name's test URL through method <paramref name="index"/>; any HTTP answer counts.</summary>
    public async Task<HostCheck> CheckAsync(string host, int index, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var resp = await _clients[index].GetAsync(DiscordHosts.Url(host), HttpCompletionOption.ResponseHeadersRead, ct);
            return new HostCheck(host, true, Math.Round(sw.Elapsed.TotalMilliseconds), null);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            return new HostCheck(host, false, null, Diagnostics.BlockingProbe.Describe(e, ct));
        }
    }

    public ValueTask DisposeAsync()
    {
        foreach (var c in _clients) c.Dispose();
        try { _process?.Dispose(); } catch (Exception) { }
        _job.Dispose();
        return ValueTask.CompletedTask;
    }
}
