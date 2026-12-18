using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using DiscordRoute.Core.Desync;
using DiscordRoute.Core.Engines;
using DiscordRoute.Core.Health;
using DiscordRoute.Core.Runtime;
using DiscordRoute.Core.WireGuard;

namespace DiscordRoute.Tests;

/// <summary>DiscordRoute's own ClientHello desync, the per-name planner and the configs they produce.</summary>
public class DesyncTests
{
    /// <summary>A minimal but well-formed ClientHello record: one other extension, then server_name.</summary>
    internal static byte[] Hello(string host)
    {
        var name = Encoding.ASCII.GetBytes(host);
        var sni = new List<byte> { 0, 0 };
        int listLen = 3 + name.Length;
        sni.AddRange([(byte)((listLen + 2) >> 8), (byte)(listLen + 2), (byte)(listLen >> 8), (byte)listLen, 0, (byte)(name.Length >> 8), (byte)name.Length]);
        sni.AddRange(name);
        byte[] groups = [0, 0x0a, 0, 4, 0, 2, 0, 0x1d], pointFormats = [0, 0x0b, 0, 2, 1, 0];
        var exts = groups.Concat(sni).Concat(pointFormats).ToArray();
        var body = new List<byte> { 3, 3 };
        body.AddRange(new byte[32]);
        body.AddRange([0, 0, 2, 0x13, 0x01, 1, 0, (byte)(exts.Length >> 8), (byte)exts.Length]);
        body.AddRange(exts);
        var hs = new List<byte> { 1, 0, (byte)(body.Count >> 8), (byte)body.Count };
        hs.AddRange(body);
        var rec = new List<byte> { 0x16, 3, 1, (byte)(hs.Count >> 8), (byte)hs.Count };
        rec.AddRange(hs);
        return rec.ToArray();
    }

    [Fact]
    public void Server_name_is_found_and_positions_resolve()
    {
        var rec = Hello("updates.discord.com");
        var sni = ClientHello.FindSni(rec)!;
        Assert.Equal("updates.discord.com", sni.Name);
        Assert.Equal("updates.discord.com", Encoding.ASCII.GetString(rec, sni.Offset, sni.Length));
        Assert.Equal(sni.Offset, ClientHello.Resolve("sni", rec, sni));
        Assert.Equal(sni.Offset + 1, ClientHello.Resolve("sni+1", rec, sni));
        Assert.Equal(sni.Offset + sni.Length, ClientHello.Resolve("end", rec, sni));
        Assert.Equal(sni.Offset + 8 + 3, ClientHello.Resolve("midsld", rec, sni));    // "updates." then "dis|cord"
        Assert.Equal(2, ClientHello.Resolve("2", rec, sni));
        Assert.Null(ClientHello.Resolve("9999", rec, sni));
        Assert.Null(ClientHello.Resolve("sni", rec, null));
        Assert.Null(ClientHello.FindSni([0x17, 3, 3, 0, 1, 0]));
        Assert.Null(ClientHello.FindSni(rec.AsSpan(0, 60)));                          // cut short: no throw
    }

    /// <summary>Strips the record headers again: what the server's TLS stack reassembles.</summary>
    static byte[] Bodies(byte[] stream)
    {
        var body = new List<byte>();
        for (int p = 0; p < stream.Length;)
        {
            int len = stream[p + 3] << 8 | stream[p + 4];
            body.AddRange(stream.AsSpan(p + 5, len).ToArray());
            p += 5 + len;
        }
        return body.ToArray();
    }

    [Fact]
    public void Record_split_cuts_inside_the_name_and_keeps_the_handshake_intact()
    {
        var rec = Hello("discord.com");
        var sni = ClientHello.FindSni(rec)!;
        var segs = DesyncStrategy.Find("rec-sni1")!.Plan(rec);
        var stream = segs.SelectMany(s => s.Data).ToArray();
        Assert.Single(segs);
        Assert.Equal(rec.Length + 5, stream.Length);
        Assert.Equal(sni.Offset + 1 - 5, stream[3] << 8 | stream[4]);                 // first record ends one byte into the name
        Assert.Equal(rec[5..], Bodies(stream));
    }

    [Fact]
    public void Tcp_cuts_after_record_cuts_are_moved_by_the_inserted_header()
    {
        var rec = Hello("gateway.discord.gg");
        var sni = ClientHello.FindSni(rec)!;
        var segs = DesyncStrategy.Find("rec-sni1-split-disorder")!.Plan(rec);
        Assert.Equal(3, segs.Count);
        Assert.Single(segs[0].Data);                                                  // split at 1
        Assert.Equal(sni.Offset + 3 + 5, segs[0].Data.Length + segs[1].Data.Length);  // split at sni+3, after one inserted header
        Assert.True(segs[1].LowTtl);
        Assert.False(segs[0].LowTtl || segs[2].LowTtl);
        Assert.Equal(rec[5..], Bodies(segs.SelectMany(s => s.Data).ToArray()));

        var oob = DesyncStrategy.Find("split2-oob")!.Plan(rec);
        Assert.Equal(2, oob[0].Data.Length);
        Assert.True(oob[0].Oob);
        Assert.Equal(rec, oob.SelectMany(s => s.Data).ToArray());                     // the junk byte is added only on the wire
    }

    [Fact]
    public void Disorder_is_dropped_when_nothing_follows_and_a_hello_without_name_is_sent_whole()
    {
        var rec = Hello("discord.com");
        var single = new DesyncStrategy("x", DisorderSegment: 0).Plan(rec);
        Assert.False(Assert.Single(single).LowTtl);
        var noName = new byte[] { 0x16, 3, 1, 0, 4, 1, 0, 0, 0 };
        var segs = DesyncStrategy.Find("sld-oob")!.Plan(noName);
        Assert.Equal(noName, Assert.Single(segs).Data);
    }

    [Fact]
    public async Task Planner_tries_the_previous_winner_first_and_routes_only_the_exceptions()
    {
        BypassMethod a = BypassMethod.RecordSplit, b = new(MethodKind.Desync, Desync: "split2-oob"), c = new(MethodKind.Tunnel);
        var ladder = new[] { a, b, c };
        var works = new Dictionary<(string, int), bool>
        {
            [("discord.com", 0)] = true,
            [("updates.discord.com", 1)] = true,
            [("cdn.discordapp.com", 1)] = true,
        };
        var calls = new List<string>();
        Task<HostCheck> Check(string h, int i, CancellationToken _)
        {
            calls.Add($"{h}#{i}");
            return Task.FromResult(new HostCheck(h, works.GetValueOrDefault((h, i)), 1, works.GetValueOrDefault((h, i)) ? null : "reset"));
        }
        var choices = await HostPlanner.ChooseAsync(["discord.com", "updates.discord.com", "cdn.discordapp.com", "dl.discordapp.net"], ladder, Check, _ => { }, default);
        Assert.Equal(["discord.com#0", "updates.discord.com#0", "updates.discord.com#1", "cdn.discordapp.com#1",
            "dl.discordapp.net#1", "dl.discordapp.net#0", "dl.discordapp.net#2"], calls);
        Assert.Null(choices[3].Method);
        Assert.Equal(3, choices[3].Failed.Count);

        var (def, routes) = HostPlanner.Routes(choices);
        Assert.Equal(a, def);
        var r = Assert.Single(routes);
        Assert.Equal(b, r.Method);
        Assert.Equal(["updates.discord.com", "cdn.discordapp.com"], r.Domains);
    }

    static WireGuardConfig Wg() => WireGuardConfig.Parse(
        "[Interface]\nPrivateKey = yAnz5TF+lXXJte14tji3zlMNq+hd2rYUIgJBgB3fBmk=\nAddress = 172.16.0.2/32\nMTU = 1280\n" +
        "[Peer]\nPublicKey = bmXOC+F1FxEMF9dyiK2H5/1SUtzH0JuVo51h2wPfgyo=\nEndpoint = 162.159.192.1:2408");

    [Fact]
    public void Per_name_routes_produce_a_valid_config_with_relay_and_tunnel()
    {
        var o = new SingBoxConfig.Options(RouteMode.Dpi, 10808, "u", "p", 9090, "s", "box.log", Wg(), "162.159.192.1",
            HostRoutes:
            [
                new(["updates.discord.com"], new BypassMethod(MethodKind.Desync, Desync: "split2-oob")),
                new(["gateway.discord.gg"], new BypassMethod(MethodKind.Spoof, Strong: true, Spoof: "wrong-sequence")),
                new(["dl.discordapp.net"], new BypassMethod(MethodKind.Tunnel)),
            ],
            RelayPort: 40000, RelayPassword: "secret");
        var json = SingBoxConfig.Build(o);
        var j = JsonNode.Parse(json)!;
        var rules = j["route"]!["rules"]!.AsArray();
        var upd = rules.First(r => r!["domain"]?[0]?.GetValue<string>() == "updates.discord.com")!;
        Assert.Equal("desync-split2-oob", (string?)upd["outbound"]);
        Assert.Equal("tcp", (string?)upd["network"]);
        var gw = rules.First(r => r!["domain"]?[0]?.GetValue<string>() == "gateway.discord.gg")!;
        Assert.Equal("wrong-sequence", (string?)gw["tls_spoof_method"]);
        Assert.Equal("wg", (string?)rules.First(r => r!["domain"]?[0]?.GetValue<string>() == "dl.discordapp.net")!["outbound"]);
        var relay = j["outbounds"]!.AsArray().Single(x => (string?)x!["type"] == "socks")!;
        Assert.Equal("split2-oob", (string?)relay["username"]);
        Assert.Equal(40000, (int)relay["server_port"]!);
        Assert.NotNull(j["endpoints"]);
        // The rest of Discord keeps the record split, after the exceptions.
        int def = rules.ToList().FindIndex(r => r!["domain_suffix"] is not null);
        Assert.True(def > rules.ToList().FindIndex(r => r!["domain"] is not null));
        Assert.True((bool)rules[def]!["tls_record_fragment"]!);
        SingBoxCheck(json);

        Assert.Throws<ArgumentException>(() => SingBoxConfig.Build(o with { RelayPort = 0 }));
        Assert.Throws<ArgumentException>(() => SingBoxConfig.Build(o with { WireGuard = null }));
    }

    [Fact]
    public void Trial_config_has_one_inbound_per_method_and_passes_sing_box_check()
    {
        var ladder = HostPlanner.Ladder(notBlocked: true, canSpoof: true, hasTunnel: true);
        var json = SingBoxConfig.BuildTrial(new SingBoxConfig.TrialOptions(
            ladder.Select((m, i) => (20000 + i, m)).ToList(), "u", "p", "trial.log", RelayPort: 40000, RelayPassword: "secret",
            WireGuard: Wg(), WireGuardEndpointIp: "162.159.192.1"));
        var j = JsonNode.Parse(json)!;
        Assert.Equal(ladder.Count, j["inbounds"]!.AsArray().Count);
        Assert.Equal(ladder.Count + 1, j["route"]!["rules"]!.AsArray().Count);
        Assert.Equal(DesyncStrategy.Catalog.Length, j["outbounds"]!.AsArray().Count(x => (string?)x!["type"] == "socks"));
        SingBoxCheck(json);
    }

    [Fact]
    public async Task Relay_reframes_the_hello_and_relays_both_ways()
    {
        await using var relay = new DesyncRelay(_ => { }, "secret");
        relay.Start();
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int serverPort = ((IPEndPoint)server.LocalEndpoint).Port;
        var hello = Hello("discord.com");
        var received = new List<byte>();
        var serverTask = Task.Run(async () =>
        {
            using var s = await server.AcceptTcpClientAsync();
            var ns = s.GetStream();
            var buf = new byte[4096];
            while (received.Count < hello.Length + 5)
            {
                int n = await ns.ReadAsync(buf);
                if (n == 0) break;
                received.AddRange(buf[..n]);
            }
            await ns.WriteAsync(Encoding.ASCII.GetBytes("pong"));
        });

        using var c = new TcpClient();
        await c.ConnectAsync(IPAddress.Loopback, relay.Port);
        var cs = c.GetStream();
        await cs.WriteAsync(new byte[] { 5, 1, 2 });
        Assert.Equal(new byte[] { 5, 2 }, await ReadN(cs, 2));
        var user = Encoding.ASCII.GetBytes("rec-sni1");
        await cs.WriteAsync(new byte[] { 1, (byte)user.Length }.Concat(user).Append((byte)6).Concat(Encoding.ASCII.GetBytes("secret")).ToArray());
        Assert.Equal(new byte[] { 1, 0 }, await ReadN(cs, 2));
        await cs.WriteAsync(new byte[] { 5, 1, 0, 1, 127, 0, 0, 1, (byte)(serverPort >> 8), (byte)serverPort });
        Assert.Equal(0, (await ReadN(cs, 10))[1]);
        await cs.WriteAsync(hello);
        Assert.Equal("pong", Encoding.ASCII.GetString(await ReadN(cs, 4)));
        await serverTask;
        Assert.Equal(hello[5..], Bodies(received.ToArray()));
        Assert.Equal(1, relay.Connections);

        // A wrong password or an unknown strategy is refused.
        using var bad = new TcpClient();
        await bad.ConnectAsync(IPAddress.Loopback, relay.Port);
        var bs = bad.GetStream();
        await bs.WriteAsync(new byte[] { 5, 1, 2 });
        await ReadN(bs, 2);
        await bs.WriteAsync(new byte[] { 1, (byte)user.Length }.Concat(user).Append((byte)5).Concat(Encoding.ASCII.GetBytes("wrong")).ToArray());
        Assert.Equal(new byte[] { 1, 1 }, await ReadN(bs, 2));
    }

    [Fact]
    public void Voice_discovery_packet_and_answer_have_discord_voice_framing()
    {
        var p = Core.Diagnostics.VoiceProbe.DiscoveryPacket();
        Assert.Equal(74, p.Length);
        Assert.Equal(new byte[] { 0, 1, 0, 70 }, p[..4]);
        Assert.All(p[8..], b => Assert.Equal(0, b));
        var answer = new byte[74]; answer[1] = 2; answer[3] = 70;
        Assert.True(Core.Diagnostics.VoiceProbe.IsAnswer(answer));
        Assert.False(Core.Diagnostics.VoiceProbe.IsAnswer(p));
        Assert.False(Core.Diagnostics.VoiceProbe.IsAnswer(answer[..6]));
    }

    [Fact]
    public void Voice_through_the_tunnel_adds_a_udp_rule_ahead_of_the_names()
    {
        var o = new SingBoxConfig.Options(RouteMode.Dpi, 10808, "u", "p", 9090, "s", "box.log", Wg(), "162.159.192.1", UdpViaTunnel: true);
        var json = SingBoxConfig.Build(o);
        var rules = JsonNode.Parse(json)!["route"]!["rules"]!.AsArray();
        int udp = rules.ToList().FindIndex(r => (string?)r!["network"] == "udp");
        Assert.True(udp >= 0 && udp < rules.ToList().FindIndex(r => r!["domain_suffix"] is not null));
        Assert.Equal("wg", (string?)rules[udp]!["outbound"]);
        SingBoxCheck(json);
        Assert.Throws<ArgumentException>(() => SingBoxConfig.Build(o with { WireGuard = null }));
    }

    static async Task<byte[]> ReadN(NetworkStream s, int n)
    {
        var b = new byte[n];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await s.ReadExactlyAsync(b, cts.Token);
        return b;
    }

    static void SingBoxCheck(string json)
    {
        var exe = TestPaths.SingBox();
        if (exe is null) return;
        var file = Path.Combine(Path.GetTempPath(), $"dr-desync-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, json);
        try
        {
            var psi = new ProcessStartInfo(exe, ["check", "-c", file]) { RedirectStandardError = true, RedirectStandardOutput = true };
            using var p = Process.Start(psi)!;
            var err = p.StandardError.ReadToEnd();
            p.WaitForExit();
            Assert.True(p.ExitCode == 0, err);
        }
        finally { File.Delete(file); }
    }
}
