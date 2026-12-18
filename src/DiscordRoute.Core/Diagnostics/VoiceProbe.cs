using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace DiscordRoute.Core.Diagnostics;

/// <summary>One voice region server's answer to the voice IP discovery packet.</summary>
public sealed record VoiceResult(string Region, string Ip, bool Ok, double? Ms, string? Error);

/// <summary>
/// Whether Discord voice's UDP gets through on this network, the way Discord's client picks its voice
/// region: latency.discord.media/rtc lists region servers, and each answers the voice "IP discovery"
/// packet (type 1, 70-byte body) on UDP 19302 with type 2 (measured 2026-12-19). A DPI that filters
/// voice matches this very packet, so its answer is a fair test of the path voice takes. The answer
/// carries the sender's public address; it is never read or kept, only that an answer came.
/// </summary>
public static class VoiceProbe
{
    public const int Port = 19302;

    /// <summary>Region servers from latency.discord.media, resolved over DNS-over-HTTPS so a poisoned resolver cannot hide them.</summary>
    public static async Task<IReadOnlyList<(string Region, string[] Ips)>> RegionsAsync(CancellationToken ct, string dohServer = "1.1.1.1")
    {
        using var http = new HttpClient(new SocketsHttpHandler
        {
            ConnectCallback = async (ctx, token) =>
            {
                var ip = IPAddress.Parse((await BlockingProbe.ResolveDohAsync(ctx.DnsEndPoint.Host, token, dohServer)).First());
                var s = DirectSockets.Apply(new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true });
                try { await s.ConnectAsync(new IPEndPoint(ip, ctx.DnsEndPoint.Port), token); return new NetworkStream(s, ownsSocket: true); }
                catch { s.Dispose(); throw; }
            },
        }) { Timeout = TimeSpan.FromSeconds(8) };
        using var doc = JsonDocument.Parse(await http.GetStringAsync("https://latency.discord.media/rtc", ct));
        return doc.RootElement.EnumerateArray()
            .Select(r => (r.GetProperty("region").GetString() ?? "?", r.GetProperty("ips").EnumerateArray().Select(i => i.GetString()!).ToArray()))
            .ToList();
    }

    /// <summary>The discovery request: type 1, length 70, a random SSRC, then an empty address and port.</summary>
    public static byte[] DiscoveryPacket()
    {
        var p = new byte[74];
        p[1] = 1; p[3] = 70;
        RandomNumberGenerator.Fill(p.AsSpan(4, 4));
        return p;
    }

    /// <summary>A discovery answer: type 2 and length 70.</summary>
    public static bool IsAnswer(ReadOnlySpan<byte> b) => b.Length >= 8 && b[0] == 0 && b[1] == 2 && b[2] == 0 && b[3] == 70;

    /// <summary>Sends the discovery packet up to <paramref name="tries"/> times; OK on the first answer.</summary>
    public static async Task<VoiceResult> DiscoverAsync(string region, IPAddress ip, CancellationToken ct, int tries = 3, int timeoutMs = 1200)
    {
        using var u = DirectSockets.Apply(new Socket(ip.AddressFamily, SocketType.Dgram, ProtocolType.Udp));
        try { await u.ConnectAsync(new IPEndPoint(ip, Port), ct); }
        catch (SocketException e) { return new VoiceResult(region, ip.ToString(), false, null, e.Message); }
        var buf = new byte[512];
        for (int i = 0; i < tries; i++)
        {
            var sw = Stopwatch.StartNew();
            await u.SendAsync(DiscoveryPacket(), SocketFlags.None, ct);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);
            try
            {
                int n = await u.ReceiveAsync(buf, SocketFlags.None, cts.Token);
                if (IsAnswer(buf.AsSpan(0, n))) return new VoiceResult(region, ip.ToString(), true, Math.Round(sw.Elapsed.TotalMilliseconds, 1), null);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (SocketException) { }   // ICMP unreachable shows up as a reset on the next receive
        }
        return new VoiceResult(region, ip.ToString(), false, null, $"no answer to {tries} tries");
    }

    /// <summary>The first few regions (Discord lists the nearest first): a second server of the region when the first stays silent.</summary>
    public static async Task<IReadOnlyList<VoiceResult>> CheckAsync(CancellationToken ct, int regions = 2, string dohServer = "1.1.1.1")
    {
        var list = await RegionsAsync(ct, dohServer);
        var results = new List<VoiceResult>();
        foreach (var (region, ips) in list.Take(regions))
        {
            VoiceResult? r = null;
            foreach (var ip in ips.Take(2))
            {
                r = await DiscoverAsync(region, IPAddress.Parse(ip), ct);
                if (r.Ok) break;
            }
            if (r is not null) results.Add(r);
        }
        return results;
    }
}
