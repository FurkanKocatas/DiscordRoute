using System.Diagnostics;
using System.Net;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using DiscordRoute.Core.Discord;
using DiscordRoute.Core.Engines;
using DiscordRoute.Core.WireGuard;

namespace DiscordRoute.Tests;

// Unit tests: no network, no admin. Keys below are throwaway values generated for the tests.
public class WireGuardConfigTests
{
    const string Key = "yAnz5TF+lXXJte14tji3zlMNq+hd2rYUIgJBgB3fBmk=";
    const string Pub = "bmXOC+F1FxEMF9dyiK2H5/1SUtzH0JuVo51h2wPfgyo=";

    [Fact]
    public void Parses_wgcf_profile_and_reports_wiresock_only_keys()
    {
        var c = WireGuardConfig.Parse($"""
            [Interface]
            PrivateKey = {Key}
            Address = 172.16.0.2/32, 2606:4700:110:8aa0::1/128
            DNS = 1.1.1.1
            MTU = 1280
            [Peer]
            PublicKey = {Pub}
            AllowedIPs = 0.0.0.0/0, ::/0
            Endpoint = engage.cloudflareclient.com:2408
            AllowedApps = discord, Discord.exe
            """);
        Assert.Equal(1280, c.Mtu);
        Assert.Equal(["172.16.0.2/32", "2606:4700:110:8aa0::1/128"], c.Addresses);
        Assert.Equal("engage.cloudflareclient.com", c.Peers[0].EndpointHost);
        Assert.Equal(2408, c.Peers[0].EndpointPort);
        Assert.Contains("Peer.AllowedApps", c.IgnoredKeys);
    }

    [Theory]
    [InlineData("[2606:4700:d0::a29f:c001]:2408", "2606:4700:d0::a29f:c001", 2408)]
    [InlineData("162.159.192.1:500", "162.159.192.1", 500)]
    public void Splits_endpoints(string ep, string host, int port)
    {
        Assert.Equal((host, port), WireGuardConfig.SplitEndpoint(ep));
    }

    [Fact]
    public void Reserved_accepts_decimal_list_and_base64()
    {
        Assert.Equal(new byte[] { 1, 2, 3 }, WireGuardConfig.ParseReserved("1, 2, 3"));
        Assert.Equal(new byte[] { 1, 2, 3 }, WireGuardConfig.ParseReserved("AQID"));
        Assert.Throws<FormatException>(() => WireGuardConfig.ParseReserved("1,2"));
    }

    [Fact]
    public void Rejects_missing_key_and_bad_key()
    {
        Assert.Throws<FormatException>(() => WireGuardConfig.Parse($"[Interface]\nAddress = 10.0.0.2/32\n[Peer]\nPublicKey = {Pub}\nEndpoint = 1.2.3.4:51820"));
        Assert.Throws<FormatException>(() => WireGuardConfig.Parse($"[Interface]\nPrivateKey = nope\nAddress = 10.0.0.2\n[Peer]\nPublicKey = {Pub}\nEndpoint = 1.2.3.4:51820"));
    }

    [Fact]
    public void Bare_addresses_get_host_prefix()
    {
        var c = WireGuardConfig.Parse($"[Interface]\nPrivateKey = {Key}\nAddress = 10.0.0.2, fd00::2\n[Peer]\nPublicKey = {Pub}\nEndpoint = 1.2.3.4:51820");
        Assert.Equal(["10.0.0.2/32", "fd00::2/128"], c.Addresses);
        Assert.Equal(["0.0.0.0/0", "::/0"], c.Peers[0].AllowedIps);
    }
}

public class EngineConfigTests
{
    static WireGuardConfig Wg() => WireGuardConfig.Parse(
        "[Interface]\nPrivateKey = yAnz5TF+lXXJte14tji3zlMNq+hd2rYUIgJBgB3fBmk=\nAddress = 172.16.0.2/32\nMTU = 1280\n" +
        "[Peer]\nPublicKey = bmXOC+F1FxEMF9dyiK2H5/1SUtzH0JuVo51h2wPfgyo=\nEndpoint = 162.159.192.1:2408\nReserved = 1,2,3");

    static SingBoxConfig.Options Opts(RouteMode m) =>
        new(m, 10808, "u", "p", 9090, "s", "box.log", m == RouteMode.WireGuard ? Wg() : null, m == RouteMode.WireGuard ? "162.159.192.1" : null);

    [Fact]
    public void Dpi_mode_fragments_only_discord_domains_and_has_no_tunnel()
    {
        var j = JsonNode.Parse(SingBoxConfig.Build(Opts(RouteMode.Dpi)))!;
        var rules = j["route"]!["rules"]!.AsArray();
        Assert.Equal("sniff", (string?)rules[0]!["action"]);
        var frag = rules.First(r => r!["tls_record_fragment"] is not null)!;
        Assert.True((bool)frag["tls_record_fragment"]!);
        Assert.Contains("discord.com", frag["domain_suffix"]!.AsArray().Select(x => (string?)x));
        Assert.Equal("direct", (string?)j["route"]!["final"]);
        Assert.Null(j["endpoints"]);
        Assert.Equal("127.0.0.1", (string?)j["inbounds"]![0]!["listen"]);
    }

    [Fact]
    public void WireGuard_mode_is_fail_closed_and_uses_warp_mtu()
    {
        var j = JsonNode.Parse(SingBoxConfig.Build(Opts(RouteMode.WireGuard)))!;
        Assert.Equal("wg", (string?)j["route"]!["final"]);
        Assert.DoesNotContain(j["route"]!["rules"]!.AsArray(), r => (string?)r!["outbound"] == "direct");
        var ep = j["endpoints"]![0]!;
        Assert.Equal(1280, (int)ep["mtu"]!);
        Assert.False((bool)ep["system"]!);
        Assert.Equal([1, 2, 3], ep["peers"]![0]!["reserved"]!.AsArray().Select(x => (int)x!));
    }

    [Fact]
    public void ProxiFyre_rule_uses_install_roots_and_protocol_choice()
    {
        var json = ProxiFyreConfig.Build(new ProxiFyreConfig.Rule([@"C:\Users\a\AppData\Local\Discord"], 10808, "u", "p", Tcp: true, Udp: false), [@"C:\x\sing-box.exe"]);
        var j = JsonNode.Parse(json)!;
        var rule = j["proxies"]![0]!;
        Assert.Equal(@"C:\Users\a\AppData\Local\Discord\", (string?)rule["appNames"]![0]);
        Assert.Equal(["TCP"], rule["supportedProtocols"]!.AsArray().Select(x => (string?)x));
        Assert.Equal("127.0.0.1:10808", (string?)rule["socks5ProxyEndpoint"]);
        Assert.True((bool)j["bypassLan"]!);
        Assert.Equal("Direct", (string?)j["dns"]!["mode"]);
    }

    [Fact]
    public void Installer_names_stay_bare_and_folders_get_a_trailing_slash()
    {
        var j = JsonNode.Parse(ProxiFyreConfig.Build(new ProxiFyreConfig.Rule(
            ["DiscordSetup", @"C:\Users\a\AppData\Local\SquirrelTemp", @"C:\x\Vesktop.exe"], 1, "u", "p", true, false), []))!;
        var names = j["proxies"]![0]!["appNames"]!.AsArray().Select(x => (string?)x).ToArray();
        Assert.Equal(["DiscordSetup", @"C:\Users\a\AppData\Local\SquirrelTemp\", @"C:\x\Vesktop.exe"], names);
    }

    [WindowsFact, SupportedOSPlatform("windows")]
    public void Capture_targets_cover_every_flavor_and_the_installer_before_any_install()
    {
        var t = DiscordLocator.CaptureTargets();
        Assert.Contains("DiscordSetup", t);
        Assert.Contains(t, x => x.EndsWith(@"\DiscordPTB\", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(t, x => x.EndsWith(@"\SquirrelTemp\", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Dns_fix_and_strong_fragment_produce_a_valid_config()
    {
        var o = Opts(RouteMode.Dpi) with { StrongFragment = true, DnsListen = "127.0.0.53" };
        var json = SingBoxConfig.Build(o);
        var j = JsonNode.Parse(json)!;
        var rules = j["route"]!["rules"]!.AsArray();
        Assert.Equal("hijack-dns", (string?)rules[0]!["action"]);           // DNS inbound handled before sniffing
        Assert.Equal("dns-in", (string?)rules[0]!["inbound"]);
        var frag = rules.First(r => r!["tls_record_fragment"] is not null)!;
        Assert.True((bool)frag["tls_fragment"]!);
        var dnsIn = j["inbounds"]!.AsArray().Single(i => (string?)i!["tag"] == "dns-in")!;
        Assert.Equal("127.0.0.53", (string?)dnsIn["listen"]);
        Assert.Equal(53, (int)dnsIn["listen_port"]!);
        AssertSingBoxAccepts(json);
    }

    [Theory]
    [InlineData("wrong-sequence")]
    [InlineData("wrong-md5")]
    [InlineData("wrong-checksum")]
    public void Forged_hello_variants_produce_a_valid_config(string method)
    {
        var o = Opts(RouteMode.Dpi) with { SpoofSni = "www.google.com", SpoofMethod = method, DohServer = "8.8.8.8" };
        var json = SingBoxConfig.Build(o);
        var j = JsonNode.Parse(json)!;
        var frag = j["route"]!["rules"]!.AsArray().First(r => r!["tls_record_fragment"] is not null)!;
        Assert.Equal("www.google.com", (string?)frag["tls_spoof"]);
        Assert.Equal(method, (string?)frag["tls_spoof_method"]);
        Assert.Equal("8.8.8.8", (string?)j["dns"]!["servers"]![0]!["server"]);
        AssertSingBoxAccepts(json);
    }

    [Fact]
    public void Dns_namespaces_cover_each_domain_and_its_subdomains()
    {
        var ns = DiscordRoute.Core.Runtime.DnsPolicy.Namespaces.ToList();
        Assert.Contains("discord.com", ns);
        Assert.Contains(".discord.com", ns);
        Assert.Contains(".discord.gg", ns);
        Assert.Contains(".discord.media", ns);
    }

    [Fact]
    public void Windows_config_has_no_tun_and_leaves_interface_choice_to_the_system()
    {
        var j = JsonNode.Parse(SingBoxConfig.Build(Opts(RouteMode.Dpi)))!;
        Assert.DoesNotContain(j["inbounds"]!.AsArray(), i => (string?)i!["type"] == "tun");
        Assert.Null(j["route"]!["auto_detect_interface"]);
        Assert.Equal("socks-in", (string?)j["route"]!["rules"]![0]!["inbound"]);
    }

    [Theory]
    [InlineData(RouteMode.Dpi)]
    [InlineData(RouteMode.WireGuard)]
    public void Mac_tun_routes_only_the_given_ranges_and_keeps_socks_for_health(RouteMode mode)
    {
        var json = SingBoxConfig.Build(Opts(mode) with { Tun = new(["162.159.128.0/20", "104.16.5.0/24"]) });
        var j = JsonNode.Parse(json)!;
        var tun = j["inbounds"]!.AsArray().Single(i => (string?)i!["type"] == "tun")!;
        Assert.True((bool)tun["auto_route"]!);
        Assert.False((bool)tun["strict_route"]!);
        Assert.Equal(["162.159.128.0/20", "104.16.5.0/24"], tun["route_address"]!.AsArray().Select(x => (string?)x));
        Assert.Equal(["198.18.0.1/30"], tun["address"]!.AsArray().Select(x => (string?)x));
        Assert.Contains(j["inbounds"]!.AsArray(), i => (string?)i!["type"] == "socks");
        Assert.Equal(["socks-in", "tun-in"], j["route"]!["rules"]![0]!["inbound"]!.AsArray().Select(x => (string?)x));
        Assert.True((bool)j["route"]!["auto_detect_interface"]!);
        AssertSingBoxAccepts(json);
    }

    [Fact]
    public void Tun_without_ranges_is_refused()
    {
        Assert.Throws<ArgumentException>(() => SingBoxConfig.Build(Opts(RouteMode.Dpi) with { Tun = new([]) }));
    }

    static void AssertSingBoxAccepts(string json)
    {
        var exe = TestPaths.SingBox();
        if (exe is null) return;
        var file = Path.Combine(Path.GetTempPath(), $"dr-check-{Guid.NewGuid():N}.json");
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

    /// <summary>Runs the real `sing-box check` when engines have been fetched (no admin, no network).</summary>
    [Theory]
    [InlineData(RouteMode.Dpi)]
    [InlineData(RouteMode.WireGuard)]
    public void Generated_config_passes_sing_box_check(RouteMode mode)
    {
        var exe = TestPaths.SingBox();
        if (exe is null) return; // engines not fetched in this checkout
        var file = Path.Combine(Path.GetTempPath(), $"dr-check-{mode}-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, SingBoxConfig.Build(Opts(mode)));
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

public class DiscordRoutesTests
{
    [Fact]
    public void Adds_only_new_public_slash_24s_and_never_warp()
    {
        var r = DiscordRoutes.Compute([
            "162.159.135.232", "162.159.143.1",      // inside the base block: nothing new
            "104.16.5.9", "104.16.5.200",            // outside: one /24
            "162.159.192.1",                         // WARP endpoint: never
            "192.168.1.10", "10.0.0.1", "198.18.0.1", "127.0.0.1",
            "2606:4700::6810:1", "not an address"]);
        Assert.Equal(["104.16.5.0/24", "162.159.128.0/20"], r);
    }

    [Fact]
    public void Base_covers_every_discord_answer_seen_so_far_but_not_warp()
    {
        foreach (var ip in new[] { "162.159.128.233", "162.159.135.232", "162.159.136.232", "162.159.137.232", "162.159.138.232", "162.159.130.234" })
            Assert.True(DiscordRoutes.Covers(DiscordRoutes.Base, IPAddress.Parse(ip)), ip);
        Assert.False(DiscordRoutes.Covers(DiscordRoutes.Base, IPAddress.Parse("162.159.192.1")));
    }

    [Fact]
    public void Voice_adds_the_cloudflare_voice_block_and_regions_outside_it()
    {
        var r = DiscordRoutes.Compute(["104.29.145.86", "136.81.7.34"], DiscordRoutes.VoiceBase);
        Assert.Equal(["104.29.0.0/16", "136.81.7.0/24", "162.159.128.0/20"], r);
    }

    [Fact]
    public async Task Unresolvable_names_are_skipped()
    {
        var r = await DiscordRoutes.BuildAsync((h, _) => h == "discord.com"
            ? Task.FromResult(new[] { "162.159.128.233" })
            : throw new HttpRequestException("no answer"), CancellationToken.None);
        Assert.Equal(DiscordRoutes.Base, r);
    }
}

public class EngineLockTests
{
    static EngineLock Lock() => EngineLock.Load(Path.Combine(TestPaths.RepoRoot(), "engines", "engines.lock.json"));

    [Fact]
    public void Windows_gets_exactly_the_artifacts_it_had_before_platforms()
    {
        var l = Lock();
        Assert.Equal(["proxifyre", "sing-box", "wgcf", "windows-packet-filter"], l.For("win-x64").Select(a => a.Name).Order());
        foreach (var name in new[] { "sing-box", "proxifyre", "windows-packet-filter" })   // the installer's lookups
            Assert.DoesNotContain("darwin", l.Get(name, "win-x64").Url);
        Assert.EndsWith("-windows-amd64.zip", l.Get("sing-box", "win-x64").Url);
    }

    [Theory]
    [InlineData("osx-arm64", "-darwin-arm64.tar.gz")]
    [InlineData("osx-x64", "-darwin-amd64.tar.gz")]
    public void Mac_gets_only_its_own_sing_box_at_the_windows_version(string platform, string suffix)
    {
        var l = Lock();
        var sb = l.Get("sing-box", platform);
        Assert.EndsWith(suffix, sb.Url);
        Assert.Equal(l.Get("sing-box", "win-x64").Version, sb.Version);
        Assert.Equal(["sing-box"], l.For(platform).Select(a => a.Name));
    }

    [Fact]
    public void Every_artifact_is_pinned_and_listed_once_per_platform()
    {
        var l = Lock();
        Assert.All(l.Artifacts, a => Assert.Matches("^[0-9A-F]{64}$", a.Sha256));
        Assert.Equal(l.Artifacts.Count, l.Artifacts.Select(a => (a.Name, a.Platform)).Distinct().Count());
    }

    [Fact]
    public void An_entry_without_platform_is_rejected()
    {
        // Otherwise it would silently disappear from every platform's list.
        Assert.ThrowsAny<JsonException>(() => EngineLock.Parse(
            """{"artifacts":[{"name":"x","version":"1","url":"https://example.com/x","license":"MIT","licenseUrl":"https://example.com"}]}"""));
    }

    [Fact]
    public void This_machine_has_a_sing_box_pinned()
    {
        if (OperatingSystem.IsWindows()) Assert.Equal("win-x64", EngineLock.CurrentPlatform);
        else if (OperatingSystem.IsMacOS()) Assert.StartsWith("osx-", EngineLock.CurrentPlatform);
        else return; // no Linux build
        Assert.NotNull(Lock().Get("sing-box", EngineLock.CurrentPlatform));
    }
}

public class DiscordLocatorTests
{
    [WindowsFact, SupportedOSPlatform("windows")]
    public void Finds_newest_app_folder_and_dead_marker()
    {
        var root = Directory.CreateTempSubdirectory("dr-lad-").FullName;
        try
        {
            var d = Path.Combine(root, "Discord");
            foreach (var v in new[] { "1.0.9200", "1.0.9273" })
            {
                Directory.CreateDirectory(Path.Combine(d, "app-" + v));
                File.WriteAllText(Path.Combine(d, "app-" + v, "Discord.exe"), "");
            }
            File.WriteAllText(Path.Combine(d, "Update.exe"), "");
            var ptb = Path.Combine(root, "DiscordPTB");
            Directory.CreateDirectory(ptb);
            File.WriteAllText(Path.Combine(ptb, "Update.exe"), "");
            File.WriteAllText(Path.Combine(ptb, ".dead"), "");

            var found = DiscordLocator.FindInstalls([root]);
            var stable = found.Single(i => i.Flavor == "Discord");
            Assert.Equal("1.0.9273", stable.CurrentVersion);
            Assert.False(stable.Uninstalled);
            Assert.EndsWith(@"\Discord\", stable.PathPrefix);
            Assert.True(found.Single(i => i.Flavor == "DiscordPTB").Uninstalled);
        }
        finally { Directory.Delete(root, true); }
    }
}
