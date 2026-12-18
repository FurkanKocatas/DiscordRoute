using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace DiscordRoute.Core.Diagnostics;

/// <summary>
/// Plain: unmodified ClientHello. TcpSplit: same bytes in two TCP segments. RecordSplitAtSni: two TLS
/// records cut inside the server name (sing-box tls_record_fragment). RecordAndTcpSplit: both, each
/// record in its own TCP segment with a short gap (sing-box tls_record_fragment + tls_fragment).
/// </summary>
public enum TlsMode { Plain, TcpSplit, RecordSplitAtSni, RecordAndTcpSplit }

public sealed record DnsResult(string Host, string[] System, string[] DoH, bool Agrees, string? Error);
public sealed record TlsResult(string Host, string Ip, TlsMode Mode, bool Ok, string Detail, double Ms);

/// <summary>
/// Classifies how the local ISP blocks Discord: DNS poisoning, SNI-based DPI, or IP blocking.
/// Runs without elevation and without changing any system setting.
/// Measured on Turksat Kablonet (2026-12-14): DNS clean, IPs reachable, TLS ClientHello with a Discord SNI
/// gets a TCP RST; TCP segmentation does not help, splitting the ClientHello into two TLS records does.
/// </summary>
public static class BlockingProbe
{
    public static readonly string[] DefaultHosts =
        ["discord.com", "gateway.discord.gg", "cdn.discordapp.com", "updates.discord.com", "latency.discord.media"];

    static readonly HttpClient Doh = new(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(5) })
    { Timeout = TimeSpan.FromSeconds(8) };

    public static async Task<DnsResult> CheckDnsAsync(string host, CancellationToken ct)
    {
        string[] sys = [], doh = [];
        try
        {
            sys = (await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct)).Select(a => a.ToString()).Order().ToArray();
            doh = (await ResolveDohAsync(host, ct)).Order().ToArray();
            // CDN answers rotate; treat "any overlap" as agreement, disjoint sets as suspicious.
            var agrees = sys.Intersect(doh).Any();
            return new DnsResult(host, sys, doh, agrees, null);
        }
        catch (Exception e) { return new DnsResult(host, sys, doh, false, e.GetBaseException().Message); }
    }

    /// <summary>DNS-over-HTTPS to Cloudflare by IP literal, so the lookup itself cannot be poisoned.</summary>
    /// <summary>DoH resolvers tried in order; some networks block 1.1.1.1 (Cloudflare JSON on /dns-query, Google JSON on /resolve).</summary>
    public static readonly string[] DohServers = ["1.1.1.1", "1.0.0.1", "8.8.8.8"];

    /// <summary>The first DoH server that answers for discord.com, or null if none does.</summary>
    public static async Task<string?> PickDohServerAsync(CancellationToken ct)
    {
        foreach (var s in DohServers)
        {
            try { if ((await ResolveDohAsync("discord.com", ct, s)).Length > 0) return s; }
            catch (Exception) when (!ct.IsCancellationRequested) { }
        }
        return null;
    }

    public static async Task<string[]> ResolveDohAsync(string host, CancellationToken ct, string server = "1.1.1.1")
    {
        var path = server.StartsWith("8.8.", StringComparison.Ordinal) ? "resolve" : "dns-query";
        using var req = new HttpRequestMessage(HttpMethod.Get, $"https://{server}/{path}?name={Uri.EscapeDataString(host)}&type=A");
        req.Headers.Accept.ParseAdd("application/dns-json");
        using var resp = await Doh.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        if (!doc.RootElement.TryGetProperty("Answer", out var ans)) return [];
        return ans.EnumerateArray()
            .Where(a => a.GetProperty("type").GetInt32() == 1)
            .Select(a => a.GetProperty("data").GetString()!)
            .ToArray();
    }

    public static Task<TlsResult> CheckTlsAsync(string host, IPAddress ip, TlsMode mode, CancellationToken ct) =>
        CheckTlsAsync(host, ip, mode, (_, net) => mode == TlsMode.Plain ? net : new ClientHelloSplitter(net, mode, Encoding.ASCII.GetBytes(host)), ct);

    /// <summary>The same handshake with the ClientHello cut by one of DiscordRoute's own desync strategies.</summary>
    public static Task<TlsResult> CheckTlsAsync(string host, IPAddress ip, Desync.DesyncStrategy strategy, CancellationToken ct, int timeoutSeconds = 8) =>
        CheckTlsAsync(host, ip, TlsMode.Plain, (sock, net) => new Desync.DesyncStream(sock, net, strategy), ct, timeoutSeconds);

    static async Task<TlsResult> CheckTlsAsync(string host, IPAddress ip, TlsMode mode, Func<Socket, NetworkStream, Stream> wrap,
        CancellationToken ct, int timeoutSeconds = 8)
    {
        var sw = Stopwatch.StartNew();
        using var sock = DirectSockets.Apply(new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true });
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            await sock.ConnectAsync(new IPEndPoint(ip, 443), cts.Token);
            var net = new NetworkStream(sock, ownsSocket: false);
            Stream wire = wrap(sock, net);
            using var ssl = new SslStream(wire, leaveInnerStreamOpen: false);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, cts.Token);
            var req = Encoding.ASCII.GetBytes($"GET / HTTP/1.1\r\nHost: {host}\r\nConnection: close\r\n\r\n");
            await ssl.WriteAsync(req, cts.Token);
            var buf = new byte[64];
            var n = await ssl.ReadAsync(buf, cts.Token);
            var status = Encoding.ASCII.GetString(buf, 0, n).Split("\r\n")[0];
            return new TlsResult(host, ip.ToString(), mode, true, status, sw.Elapsed.TotalMilliseconds);
        }
        catch (Exception e)
        {
            return new TlsResult(host, ip.ToString(), mode, false, Describe(e, ct), sw.Elapsed.TotalMilliseconds);
        }
    }

    /// <summary>
    /// Short English cause first ("reset", "timeout"), then the OS message, which is in the user's
    /// language: a reset means a filter answered, a timeout that packets were dropped.
    /// </summary>
    public static string Describe(Exception e, CancellationToken ct)
    {
        for (var x = e; x is not null; x = x.InnerException)
        {
            switch (x)
            {
                case OperationCanceledException when !ct.IsCancellationRequested: return "timeout (no answer)";
                case SocketException { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted } s: return "reset: " + s.Message;
                case SocketException { SocketErrorCode: SocketError.ConnectionRefused } s: return "refused: " + s.Message;
                case SocketException { SocketErrorCode: SocketError.TimedOut } s: return "timeout: " + s.Message;
                case System.Security.Authentication.AuthenticationException a: return "TLS: " + a.GetBaseException().Message;
            }
        }
        return e.GetBaseException().Message;
    }
}

/// <summary>
/// Rewrites only the first TLS record (the ClientHello). TcpSplit sends it in two TCP segments;
/// RecordSplitAtSni re-frames it as two TLS records with the cut inside the server name.
/// </summary>
sealed class ClientHelloSplitter(NetworkStream inner, TlsMode mode, byte[] sni) : Stream
{
    bool _first = true;

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        if (!_first || buffer.Length < 6 || buffer.Span[0] != 0x16)
        {
            await inner.WriteAsync(buffer, ct);
            return;
        }
        _first = false;
        var b = buffer.ToArray();
        var at = b.AsSpan().IndexOf(sni);
        int cut = at > 5 ? at + Math.Max(1, sni.Length / 2) : 6; // middle of the hostname, else right after the header

        if (mode == TlsMode.TcpSplit)
        {
            await inner.WriteAsync(b.AsMemory(0, cut), ct);
            await inner.FlushAsync(ct);
            await Task.Delay(20, ct);
            await inner.WriteAsync(b.AsMemory(cut), ct);
            return;
        }

        int bodyLen = b.Length - 5, k = cut - 5;
        var r1 = new byte[5 + k];
        var r2 = new byte[5 + bodyLen - k];
        WriteHeader(r1, b, k); Buffer.BlockCopy(b, 5, r1, 5, k);
        WriteHeader(r2, b, bodyLen - k); Buffer.BlockCopy(b, 5 + k, r2, 5, bodyLen - k);
        await inner.WriteAsync(r1, ct);
        if (mode == TlsMode.RecordAndTcpSplit)
        {
            await inner.FlushAsync(ct);
            await Task.Delay(20, ct);
        }
        await inner.WriteAsync(r2, ct);
    }

    static void WriteHeader(byte[] dst, byte[] src, int len)
    {
        dst[0] = 0x16; dst[1] = src[1]; dst[2] = src[2];
        dst[3] = (byte)(len >> 8); dst[4] = (byte)len;
    }

    public override void Write(byte[] buffer, int offset, int count) =>
        WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => inner.ReadAsync(buffer, ct);
    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
    public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
    public override void Flush() => inner.Flush();
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
}
