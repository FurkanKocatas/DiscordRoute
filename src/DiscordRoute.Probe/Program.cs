// drprobe: reports how THIS process's traffic leaves the machine.
// The verify step publishes two copies, drprobe-in.exe (listed in the capture engine's app list)
// and drprobe-out.exe (not listed), runs both and compares:
//   TCP  : Cloudflare trace over HTTPS  -> egress IP + "warp=on/off"
//   TLS  : plain TLS handshake to discord.com (reset by SNI DPI on blocking ISPs)
//   UDP  : STUN binding request to stun.cloudflare.com:3478 -> egress IP seen over UDP
//          (not DNS: capture engines keep port 53 direct by design)
// Output: one JSON object on stdout. No dependencies, trimming-safe.
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;

var results = new List<(string key, string value)>
{
    ("process", Path.GetFileName(Environment.ProcessPath ?? "drprobe")),
    ("pid", Environment.ProcessId.ToString()),
};

var tcp = await Timed(TraceAsync);
results.Add(("tcp_ok", tcp.ok ? "true" : "false"));
results.Add(("tcp_ms", tcp.ms));
results.Add(("tcp_ip", tcp.ok ? Field(tcp.value, "ip") : ""));
results.Add(("tcp_warp", tcp.ok ? Field(tcp.value, "warp") : ""));
results.Add(("tcp_colo", tcp.ok ? Field(tcp.value, "colo") : ""));
if (!tcp.ok) results.Add(("tcp_error", tcp.value));

var tls = await Timed(() => TlsAsync("discord.com"));
results.Add(("discord_tls_ok", tls.ok ? "true" : "false"));
results.Add(("discord_tls_ms", tls.ms));
results.Add(("discord_tls_detail", tls.value));

var udp = await Timed(StunAsync);
results.Add(("udp_ok", udp.ok ? "true" : "false"));
results.Add(("udp_ms", udp.ms));
results.Add(("udp_ip", udp.ok ? udp.value : ""));
if (!udp.ok) results.Add(("udp_error", udp.value));

var sb = new StringBuilder("{");
sb.AppendJoin(",", results.Select(r => $"\"{r.key}\":\"{Escape(r.value)}\""));
Console.WriteLine(sb.Append('}'));
return 0;

static async Task<(bool ok, string value, string ms)> Timed(Func<Task<string>> f)
{
    var sw = Stopwatch.StartNew();
    try { var v = await f(); return (true, v, sw.Elapsed.TotalMilliseconds.ToString("F0")); }
    catch (Exception e) { return (false, e.GetBaseException().Message, sw.Elapsed.TotalMilliseconds.ToString("F0")); }
}

static async Task<string> TraceAsync()
{
    using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(8) })
    { Timeout = TimeSpan.FromSeconds(12) };
    return await http.GetStringAsync("https://www.cloudflare.com/cdn-cgi/trace");
}

static async Task<string> TlsAsync(string host)
{
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var addrs = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, cts.Token);
    using var tcp = new TcpClient(AddressFamily.InterNetwork);
    await tcp.ConnectAsync(addrs[0], 443, cts.Token);
    using var ssl = new SslStream(tcp.GetStream());
    await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, cts.Token);
    return $"handshake ok ({ssl.SslProtocol}) via {addrs[0]}";
}

static async Task<string> StunAsync()
{
    // RFC 5389 Binding Request: type 0x0001, length 0, magic cookie, 96-bit transaction id.
    var req = new byte[20];
    req[1] = 0x01;
    req[4] = 0x21; req[5] = 0x12; req[6] = 0xA4; req[7] = 0x42;
    Random.Shared.NextBytes(req.AsSpan(8, 12));
    var addrs = await Dns.GetHostAddressesAsync("stun.cloudflare.com", AddressFamily.InterNetwork);
    using var udp = new UdpClient(AddressFamily.InterNetwork);
    var server = new IPEndPoint(addrs[0], 3478);
    for (int attempt = 0; attempt < 3; attempt++)
    {
        await udp.SendAsync(req, server);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            var m = (await udp.ReceiveAsync(cts.Token)).Buffer;
            int i = 20;
            while (i + 4 <= m.Length)
            {
                int type = (m[i] << 8) | m[i + 1], len = (m[i + 2] << 8) | m[i + 3];
                if (type == 0x0020 && m[i + 5] == 0x01) // XOR-MAPPED-ADDRESS, IPv4
                    return $"{m[i + 8] ^ 0x21}.{m[i + 9] ^ 0x12}.{m[i + 10] ^ 0xA4}.{m[i + 11] ^ 0x42}";
                i += 4 + ((len + 3) & ~3);
            }
            throw new InvalidDataException("STUN reply without XOR-MAPPED-ADDRESS");
        }
        catch (OperationCanceledException) { }
    }
    throw new TimeoutException("no STUN reply from stun.cloudflare.com:3478 after 3 tries");
}

static string Field(string trace, string key) =>
    trace.Split('\n').FirstOrDefault(l => l.StartsWith(key + "=", StringComparison.Ordinal))?[(key.Length + 1)..].Trim() ?? "";

static string Escape(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", " ").Replace("\r", "");
