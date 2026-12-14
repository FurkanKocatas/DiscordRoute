using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using DiscordRoute.Core.Health;

namespace DiscordRoute.Core.Diagnostics;

public sealed record BenchResult(string Target, int Sent, int Lost, double Median, double P95, double P99, double Max);

/// <summary>
/// Measures the path of a NON-captured process (this one): UDP request/response round trips, the
/// way a game's traffic behaves. Run once with the capture engine stopped and once running; the
/// difference is the overhead the engine adds to everyone else (IT-07). Best target: a closed UDP
/// port on the LAN router (default gateway), which answers with ICMP port unreachable in about 1 ms.
/// </summary>
public static class PathBench
{
    /// <summary>TCP handshake time to a LAN service (router web UI): SYN leaves through the capture engine, SYN-ACK comes back.</summary>
    public static async Task<BenchResult> TcpConnectAsync(IPEndPoint target, int count, TimeSpan gap, CancellationToken ct)
    {
        var rtts = new List<double>(count);
        int lost = 0;
        for (int i = 0; i < count; i++)
        {
            using var s = new Socket(target.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true, LingerState = new LingerOption(true, 0) };
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(1));
            var sw = Stopwatch.StartNew();
            try { await s.ConnectAsync(target, cts.Token); rtts.Add(sw.Elapsed.TotalMilliseconds); }
            catch (Exception) when (!ct.IsCancellationRequested) { lost++; }
            await Task.Delay(gap, ct);
        }
        return Summarize(target, count, lost, rtts);
    }

    static BenchResult Summarize(IPEndPoint target, int count, int lost, List<double> rtts)
    {
        rtts.Sort();
        double P(double p) => rtts.Count == 0 ? double.NaN : rtts[Math.Min(rtts.Count - 1, (int)Math.Ceiling(p * rtts.Count) - 1)];
        return new BenchResult(target.ToString(), count, lost, Math.Round(P(0.5), 3), Math.Round(P(0.95), 3), Math.Round(P(0.99), 3), Math.Round(rtts.LastOrDefault(), 3));
    }

    public static async Task<BenchResult> UdpAsync(IPEndPoint target, int count, TimeSpan gap, CancellationToken ct)
    {
        using var udp = new UdpClient(target.AddressFamily);
        udp.Connect(target);
        var rtts = new List<double>(count);
        int lost = 0;
        ushort id = (ushort)Random.Shared.Next();
        for (int i = 0; i < count; i++)
        {
            var q = Socks5Udp.DnsQuery("example.com", id++);
            var sw = Stopwatch.StartNew();
            await udp.SendAsync(q, ct);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(1));
            try
            {
                while (true)
                {
                    var r = await udp.ReceiveAsync(cts.Token);
                    if (r.Buffer.Length >= 2 && r.Buffer[0] == q[0] && r.Buffer[1] == q[1]) break; // ignore late replies
                }
                rtts.Add(sw.Elapsed.TotalMilliseconds);
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset)
            {
                // ICMP port unreachable from a closed port: a LAN-only, sub-millisecond echo whose
                // outbound leg is a normal UDP packet (what the capture engine inspects).
                rtts.Add(sw.Elapsed.TotalMilliseconds);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { lost++; }
            await Task.Delay(gap, ct);
        }
        return Summarize(target, count, lost, rtts);
    }
}
