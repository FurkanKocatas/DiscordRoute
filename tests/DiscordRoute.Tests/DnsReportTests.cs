using System.Net;
using System.Net.Sockets;
using DiscordRoute.Core.Diagnostics;

namespace DiscordRoute.Tests;

public class DnsQueryTests
{
    [Fact]
    public void A_query_is_one_question_for_an_A_record_with_recursion()
    {
        var q = DnsQuery.BuildQuery(0x1234, "discord.com");
        byte[] expected =
        [
            0x12, 0x34, 0x01, 0x00, 0, 1, 0, 0, 0, 0, 0, 0,
            7, (byte)'d', (byte)'i', (byte)'s', (byte)'c', (byte)'o', (byte)'r', (byte)'d',
            3, (byte)'c', (byte)'o', (byte)'m', 0,
            0, 1, 0, 1,
        ];
        Assert.Equal(expected, q);
        Assert.Throws<ArgumentException>(() => DnsQuery.BuildQuery(1, "bad..name"));
    }

    [Fact]
    public void Answers_with_compressed_names_and_a_CNAME_chain_are_read()
    {
        var a = DnsQuery.Parse(Response(0x1234, rcode: 0, "discord.com", cname: true, "162.159.128.233", "162.159.135.232"));
        Assert.Equal(0, a.Rcode);
        Assert.Equal(["162.159.128.233", "162.159.135.232"], a.Addresses);
    }

    [Fact]
    public void A_refusal_is_reported_by_its_code()
    {
        var a = DnsQuery.Parse(Response(7, rcode: 5, "discord.com", cname: false));
        Assert.Equal("REFUSED", a.RcodeName);
        Assert.Empty(a.Addresses);
        Assert.Throws<InvalidDataException>(() => DnsQuery.Parse([1, 2, 3]));
    }

    [Fact]
    public async Task A_server_is_asked_directly_and_stray_packets_are_ignored()
    {
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var ep = (IPEndPoint)server.Client.LocalEndPoint!;
        var serve = Task.Run(async () =>
        {
            var r = await server.ReceiveAsync();
            var id = (ushort)(r.Buffer[0] << 8 | r.Buffer[1]);
            await server.SendAsync(Response((ushort)(id ^ 0xFFFF), 0, "discord.com", false, "6.6.6.6"), r.RemoteEndPoint);  // wrong id
            await server.SendAsync(Response(id, 0, "discord.com", false, "195.175.254.2"), r.RemoteEndPoint);
        });
        var answer = await DnsQuery.QueryAsync(ep, "discord.com", CancellationToken.None);
        await serve;
        Assert.Equal(["195.175.254.2"], answer.Addresses);
    }

    [Fact]
    public async Task A_silent_server_times_out()
    {
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var ep = (IPEndPoint)server.Client.LocalEndPoint!;
        await Assert.ThrowsAsync<TimeoutException>(() => DnsQuery.QueryAsync(ep, "discord.com", CancellationToken.None, timeoutMs: 300));
    }

    [Fact]
    public void Network_DNS_servers_can_be_listed_here()
    {
        var servers = DnsQuery.NetworkServers();
        Assert.All(servers, s => Assert.False(IPAddress.IsLoopback(s)));
    }

    /// <summary>A DNS response: header, the question, an optional CNAME, then A records (names compressed).</summary>
    static byte[] Response(ushort id, int rcode, string host, bool cname, params string[] ips)
    {
        var q = DnsQuery.BuildQuery(id, host);
        var m = new List<byte>(q);
        m[2] = 0x81; m[3] = (byte)(0x80 | rcode);                   // response, recursion available
        int answers = ips.Length + (cname ? 1 : 0);
        m[6] = (byte)(answers >> 8); m[7] = (byte)answers;
        int nameAt = 12;
        if (cname)
        {
            // discord.com CNAME edge.discord.com: target written as "edge" + pointer to the question name
            m.AddRange([0xC0, 12, 0, 5, 0, 1, 0, 0, 0, 60, 0, 7, 4, (byte)'e', (byte)'d', (byte)'g', (byte)'e', 0xC0, 12]);
            nameAt = m.Count - 7;                                   // the "edge" label of the CNAME data
        }
        foreach (var ip in ips)
        {
            m.AddRange([0xC0, (byte)nameAt, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4]);
            m.AddRange(IPAddress.Parse(ip).GetAddressBytes());
        }
        return [.. m];
    }
}

public class NetworkReportDnsTests
{
    [Fact]
    public void Answers_are_compared_with_DNS_over_HTTPS()
    {
        string[] doh = ["162.159.128.233", "162.159.135.232"];
        Assert.Equal(("ok", false), NetworkReport.Compare(["162.159.135.232"], doh));
        Assert.Equal(("WRONG 195.175.254.2", true), NetworkReport.Compare(["195.175.254.2"], doh));
        Assert.Equal(("no address", true), NetworkReport.Compare([], doh));
        Assert.False(NetworkReport.Compare(["195.175.254.2"], []).Bad);   // nothing to compare with
    }

    [Fact]
    public void A_poisoned_network_with_the_fix_on_is_not_reported_as_correct()
    {
        // The friend's report: Windows resolver ok only because the fix was on.
        var line = NetworkReport.DnsVerdict(networkAsked: true, networkWrong: true, systemWrong: false, fixActive: true);
        Assert.Contains("network's DNS server gives wrong answers", line);
        Assert.Contains("fix is active", line);

        Assert.Equal("  DNS answers are correct.", NetworkReport.DnsVerdict(true, false, false, false));
        Assert.Contains("encrypted DNS", NetworkReport.DnsVerdict(true, true, false, false));
        Assert.Contains("fix is needed", NetworkReport.DnsVerdict(true, true, true, false));
        Assert.Contains("please send this report", NetworkReport.DnsVerdict(true, true, true, true));
    }
}
