using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace DiscordRoute.Core.Health;

/// <summary>
/// Minimal SOCKS5 UDP ASSOCIATE client (RFC 1928 + RFC 1929 auth), the same path ProxiFyre uses for
/// Discord's UDP. Used to measure UDP round trip and loss through the engine.
/// </summary>
public sealed class Socks5Udp : IDisposable
{
    readonly TcpClient _control = new(AddressFamily.InterNetwork);
    readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));
    IPEndPoint _relay = null!;

    public static async Task<Socks5Udp> OpenAsync(int port, string user, string pass, CancellationToken ct)
    {
        var s = new Socks5Udp();
        try
        {
            await s._control.ConnectAsync(IPAddress.Loopback, port, ct);
            var ns = s._control.GetStream();
            await ns.WriteAsync(new byte[] { 5, 1, 2 }, ct);                 // VER, NMETHODS, USER/PASS
            var r = await ReadExactly(ns, 2, ct);
            if (r[0] != 5 || r[1] != 2) throw new IOException($"SOCKS method rejected ({r[1]})");

            var u = Encoding.UTF8.GetBytes(user); var p = Encoding.UTF8.GetBytes(pass);
            await ns.WriteAsync((byte[])[1, (byte)u.Length, .. u, (byte)p.Length, .. p], ct);
            r = await ReadExactly(ns, 2, ct);
            if (r[1] != 0) throw new IOException("SOCKS auth failed");

            var local = (IPEndPoint)s._udp.Client.LocalEndPoint!;
            var req = new byte[10] { 5, 3, 0, 1, 127, 0, 0, 1, 0, 0 };        // UDP ASSOCIATE from 127.0.0.1:port
            BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(8), (ushort)local.Port);
            await ns.WriteAsync(req, ct);
            r = await ReadExactly(ns, 10, ct);
            if (r[1] != 0) throw new IOException($"UDP ASSOCIATE failed ({r[1]})");
            if (r[3] != 1) throw new IOException("relay is not IPv4");
            var relayIp = new IPAddress(r.AsSpan(4, 4));
            if (relayIp.Equals(IPAddress.Any)) relayIp = IPAddress.Loopback;
            s._relay = new IPEndPoint(relayIp, BinaryPrimitives.ReadUInt16BigEndian(r.AsSpan(8)));
            return s;
        }
        catch { s.Dispose(); throw; }
    }

    /// <summary>Sends one datagram to dst through the relay and waits for one reply. Returns RTT or null on timeout.</summary>
    public async Task<(double? Ms, byte[]? Reply)> ExchangeAsync(IPEndPoint dst, byte[] payload, TimeSpan timeout, CancellationToken ct)
    {
        var pkt = new byte[10 + payload.Length];
        pkt[3] = 1;                                                             // RSV RSV FRAG=0 ATYP=IPv4
        dst.Address.MapToIPv4().GetAddressBytes().CopyTo(pkt, 4);
        BinaryPrimitives.WriteUInt16BigEndian(pkt.AsSpan(8), (ushort)dst.Port);
        payload.CopyTo(pkt, 10);

        var sw = Stopwatch.StartNew();
        await _udp.SendAsync(pkt, _relay, ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            while (true)
            {
                var res = await _udp.ReceiveAsync(cts.Token);
                if (res.Buffer.Length < 10) continue;
                return (sw.Elapsed.TotalMilliseconds, res.Buffer[10..]);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return (null, null); }
    }

    static async Task<byte[]> ReadExactly(NetworkStream ns, int n, CancellationToken ct)
    {
        var b = new byte[n];
        await ns.ReadExactlyAsync(b, ct);
        return b;
    }

    public void Dispose() { _udp.Dispose(); _control.Dispose(); }

    /// <summary>A tiny DNS A query (id randomised) used as the UDP probe payload.</summary>
    public static byte[] DnsQuery(string name, ushort id)
    {
        var q = new List<byte> { (byte)(id >> 8), (byte)id, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
        foreach (var l in name.Split('.')) { q.Add((byte)l.Length); q.AddRange(Encoding.ASCII.GetBytes(l)); }
        q.AddRange([0, 0, 1, 0, 1]);
        return q.ToArray();
    }
}
