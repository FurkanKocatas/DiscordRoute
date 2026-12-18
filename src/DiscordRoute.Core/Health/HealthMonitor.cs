using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace DiscordRoute.Core.Health;

public sealed record HealthSample(
    DateTimeOffset At,
    bool TcpOk,
    double? TcpMs,          // full HTTPS API request through the engine: health check, not a ping (about 3 round trips + server time)
    string? TcpError,
    int UdpSent,
    int UdpLost,
    double? UdpAvgMs,       // DNS over UDP to 1.1.1.1 through SOCKS5 UDP ASSOCIATE
    long UpBytes,
    long DownBytes,
    int Connections,
    double EngineCpu,
    double EngineMemMb,
    double? PingMs = null)  // one network round trip on Discord's route: TCP handshake to Discord's edge (DPI mode) or UDP through the tunnel
{
    public double UdpLossPercent => UdpSent == 0 ? 0 : 100.0 * UdpLost / UdpSent;
}

/// <summary>One URL fetched through the engine: any HTTP answer means the TLS handshake got through.</summary>
public sealed record HostCheck(string Host, bool Ok, double? Ms, string? Error);

/// <summary>
/// Probes the running engine exactly the way Discord's traffic flows through it (SOCKS5 with the
/// session credentials), and reads byte counters from sing-box's Clash API.
/// </summary>
public sealed class HealthMonitor(int socksPort, string user, string pass, int clashPort, string clashSecret, bool throughTunnel = false) : IDisposable
{
    IPAddress? _edge;
    DateTime _edgeAt;

    /// <summary>
    /// Ping comparable to what users expect: one round trip. In DPI mode Discord's packets leave
    /// directly, so a TCP handshake to Discord's edge (not filtered: the DPI only reacts to the TLS
    /// hello) is exactly that path. In tunnel mode the UDP probe already crosses the tunnel.
    /// </summary>
    async Task<double?> DirectPingAsync(CancellationToken ct)
    {
        if (_edge is null || DateTime.UtcNow - _edgeAt > TimeSpan.FromMinutes(10))
        {
            _edge = (await Dns.GetHostAddressesAsync("discord.com", AddressFamily.InterNetwork, ct)).FirstOrDefault();
            _edgeAt = DateTime.UtcNow;
        }
        if (_edge is null) return null;
        var rtts = new List<double>();
        for (int i = 0; i < 3; i++)
        {
            using var s = DirectSockets.Apply(new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true, LingerState = new LingerOption(true, 0) });
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            var sw = Stopwatch.StartNew();
            try { await s.ConnectAsync(new IPEndPoint(_edge, 443), cts.Token); rtts.Add(sw.Elapsed.TotalMilliseconds); }
            catch (Exception) when (!ct.IsCancellationRequested) { }
        }
        if (rtts.Count == 0) return null;
        rtts.Sort();
        return Math.Round(rtts[rtts.Count / 2], 1);
    }

    readonly HttpClient _viaEngine = new(new SocketsHttpHandler
    {
        Proxy = new WebProxy($"socks5://127.0.0.1:{socksPort}") { Credentials = new NetworkCredential(user, pass) },
        UseProxy = true,
        ConnectTimeout = TimeSpan.FromSeconds(8),
        PooledConnectionLifetime = TimeSpan.Zero, // new connection each probe: measures connect + TLS like a fresh Discord request
    })
    { Timeout = TimeSpan.FromSeconds(10) };

    readonly HttpClient _clash = new() { BaseAddress = new Uri($"http://127.0.0.1:{clashPort}"), Timeout = TimeSpan.FromSeconds(3) };
    ushort _dnsId = (ushort)Random.Shared.Next();

    /// <summary>
    /// What Discord needs before it can start: the API, and the updater, which runs first and loops on
    /// "Update failed" while it is blocked. Both names share Cloudflare addresses, yet a DPI can let a
    /// record split through for one and not the other (Superonline report, 2026-12-18), so each is
    /// checked by name.
    /// </summary>
    public static readonly string[] StartupUrls = ["https://discord.com/api/v9/gateway", "https://updates.discord.com/"];

    /// <summary>Fetches each URL through the engine, one after another; the status code does not matter.</summary>
    public async Task<HostCheck[]> CheckHostsAsync(IReadOnlyList<string> urls, CancellationToken ct)
    {
        var results = new HostCheck[urls.Count];
        for (int i = 0; i < urls.Count; i++)
        {
            var host = new Uri(urls[i]).Host;
            var sw = Stopwatch.StartNew();
            try
            {
                using var resp = await _viaEngine.GetAsync(urls[i], HttpCompletionOption.ResponseHeadersRead, ct);
                results[i] = new(host, true, Math.Round(sw.Elapsed.TotalMilliseconds), null);
            }
            catch (Exception e) when (!ct.IsCancellationRequested) { results[i] = new(host, false, null, e.GetBaseException().Message); }
        }
        return results;
    }

    public async Task<HealthSample> SampleAsync(Func<(double cpu, double mem)> engineUsage, int udpProbes, CancellationToken ct)
    {
        bool tcpOk = false; double? tcpMs = null; string? tcpErr = null;
        var sw = Stopwatch.StartNew();
        try
        {
            using var resp = await _viaEngine.GetAsync("https://discord.com/api/v9/gateway", ct);
            tcpOk = resp.StatusCode == HttpStatusCode.OK;
            tcpMs = sw.Elapsed.TotalMilliseconds;
            if (!tcpOk) tcpErr = $"HTTP {(int)resp.StatusCode}";
        }
        catch (Exception e) when (!ct.IsCancellationRequested) { tcpErr = e.GetBaseException().Message; }

        int lost = 0; var rtts = new List<double>();
        try
        {
            using var udp = await Socks5Udp.OpenAsync(socksPort, user, pass, ct);
            var dst = new IPEndPoint(IPAddress.Parse("1.1.1.1"), 53);
            for (int i = 0; i < udpProbes; i++)
            {
                // A neutral name: ISPs that intercept port 53 may drop or stall queries for Discord's
                // names, which would show up here as packet loss that Discord's traffic does not have.
                var (ms, _) = await udp.ExchangeAsync(dst, Socks5Udp.DnsQuery("cloudflare.com", _dnsId++), TimeSpan.FromSeconds(2), ct);
                if (ms is null) lost++; else rtts.Add(ms.Value);
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested) { lost = udpProbes; }

        long up = 0, down = 0; int conns = 0;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "/connections");
            req.Headers.Authorization = new("Bearer", clashSecret);
            using var resp = await _clash.SendAsync(req, ct);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            up = doc.RootElement.GetProperty("uploadTotal").GetInt64();
            down = doc.RootElement.GetProperty("downloadTotal").GetInt64();
            conns = doc.RootElement.TryGetProperty("connections", out var c) && c.ValueKind == JsonValueKind.Array ? c.GetArrayLength() : 0;
        }
        catch (Exception) when (!ct.IsCancellationRequested) { }

        double? udpAvg = rtts.Count > 0 ? Math.Round(rtts.Average(), 1) : null;
        double? ping = null;
        try { ping = throughTunnel ? udpAvg : await DirectPingAsync(ct); }
        catch (Exception) when (!ct.IsCancellationRequested) { }

        var (cpu, mem) = engineUsage();
        return new HealthSample(DateTimeOffset.Now, tcpOk, tcpMs, tcpErr, udpProbes, lost,
            udpAvg, up, down, conns, cpu, mem, ping);
    }

    public void Dispose() { _viaEngine.Dispose(); _clash.Dispose(); }
}
