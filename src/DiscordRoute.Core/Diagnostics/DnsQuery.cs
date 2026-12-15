using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace DiscordRoute.Core.Diagnostics;

/// <summary>Answer of one plain DNS query: the response code and the IPv4 addresses it carried.</summary>
public sealed record DnsAnswer(int Rcode, string[] Addresses)
{
    public string RcodeName => Rcode switch { 0 => "NOERROR", 2 => "SERVFAIL", 3 => "NXDOMAIN", 5 => "REFUSED", _ => "RCODE " + Rcode };
}

/// <summary>
/// A minimal DNS client (UDP, A records) that asks one server directly. The network check uses it to
/// see what the network's own DNS server answers: the system resolver cannot show that while
/// DiscordRoute's DNS fix (Windows NRPT, macOS /etc/resolver) sends Discord names elsewhere.
/// </summary>
public static class DnsQuery
{
    /// <summary>Asks <paramref name="server"/>:53 for the A records of <paramref name="host"/>.</summary>
    /// <exception cref="TimeoutException">No answer within <paramref name="timeoutMs"/>.</exception>
    public static async Task<DnsAnswer> QueryAsync(IPEndPoint server, string host, CancellationToken ct, int timeoutMs = 3000)
    {
        var id = (ushort)RandomNumberGenerator.GetInt32(1, 65536);
        var query = BuildQuery(id, host);
        using var udp = new UdpClient(server.AddressFamily);
        udp.Connect(server);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        try
        {
            await udp.SendAsync(query, cts.Token);
            while (true)
            {
                var r = await udp.ReceiveAsync(cts.Token);
                if (r.Buffer.Length >= 2 && BinaryPrimitives.ReadUInt16BigEndian(r.Buffer) == id) return Parse(r.Buffer);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"no answer within {timeoutMs} ms");
        }
    }

    public static Task<DnsAnswer> QueryAsync(IPAddress server, string host, CancellationToken ct, int timeoutMs = 3000) =>
        QueryAsync(new IPEndPoint(server, 53), host, ct, timeoutMs);

    /// <summary>Standard query, recursion desired, one question: <paramref name="host"/> IN A.</summary>
    public static byte[] BuildQuery(ushort id, string host)
    {
        var labels = host.TrimEnd('.').Split('.');
        if (labels.Any(l => l.Length is 0 or > 63)) throw new ArgumentException("not a host name: " + host, nameof(host));
        var msg = new List<byte>(12 + host.Length + 6);
        msg.AddRange([(byte)(id >> 8), (byte)id, 0x01, 0x00, 0, 1, 0, 0, 0, 0, 0, 0]);
        foreach (var l in labels)
        {
            msg.Add((byte)l.Length);
            msg.AddRange(System.Text.Encoding.ASCII.GetBytes(l));
        }
        msg.AddRange([0, 0, 1, 0, 1]);   // end of name, QTYPE A, QCLASS IN
        return [.. msg];
    }

    /// <summary>Reads the response code and every A record (CNAME chains and name compression included).</summary>
    public static DnsAnswer Parse(byte[] m)
    {
        if (m.Length < 12) throw new InvalidDataException("DNS answer shorter than its header");
        int rcode = m[3] & 0x0F;
        int qd = BinaryPrimitives.ReadUInt16BigEndian(m.AsSpan(4));
        int an = BinaryPrimitives.ReadUInt16BigEndian(m.AsSpan(6));
        int pos = 12;
        for (int i = 0; i < qd; i++) pos = SkipName(m, pos) + 4;
        var addrs = new List<string>();
        for (int i = 0; i < an; i++)
        {
            pos = SkipName(m, pos);
            if (pos + 10 > m.Length) throw new InvalidDataException("DNS record cut short");
            int type = BinaryPrimitives.ReadUInt16BigEndian(m.AsSpan(pos));
            int len = BinaryPrimitives.ReadUInt16BigEndian(m.AsSpan(pos + 8));
            pos += 10;
            if (pos + len > m.Length) throw new InvalidDataException("DNS record data cut short");
            if (type == 1 && len == 4) addrs.Add(new IPAddress(m.AsSpan(pos, 4)).ToString());
            pos += len;
        }
        return new DnsAnswer(rcode, [.. addrs]);
    }

    static int SkipName(byte[] m, int pos)
    {
        while (true)
        {
            if (pos >= m.Length) throw new InvalidDataException("DNS name runs past the end");
            int len = m[pos];
            if ((len & 0xC0) == 0xC0) return pos + 2;   // compression pointer ends the name
            if (len == 0) return pos + 1;
            pos += len + 1;
        }
    }

    /// <summary>
    /// IPv4 DNS servers of the interfaces that reach the internet (up, with a default gateway): what the
    /// network hands out, usually the modem or the ISP's resolver. Loopback addresses are skipped.
    /// </summary>
    public static IReadOnlyList<IPAddress> NetworkServers()
    {
        var servers = new List<IPAddress>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up ||
                nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            IPInterfaceProperties p;
            try { p = nic.GetIPProperties(); }
            catch (NetworkInformationException) { continue; }
            if (!p.GatewayAddresses.Any(g => !g.Address.Equals(IPAddress.Any) && !g.Address.Equals(IPAddress.IPv6Any))) continue;
            try
            {
                foreach (var d in p.DnsAddresses)
                    if (d.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(d) && !servers.Contains(d)) servers.Add(d);
            }
            catch (PlatformNotSupportedException) { }
        }
        return servers;
    }
}
