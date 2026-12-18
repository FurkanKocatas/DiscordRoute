using System.Text.Json;
using System.Text.Json.Nodes;
using DiscordRoute.Core.WireGuard;

namespace DiscordRoute.Core.Engines;

public enum RouteMode
{
    /// <summary>Direct connection; TLS ClientHello split into two TLS records for Discord domains (sing-box tls_record_fragment).</summary>
    Dpi,
    /// <summary>Everything captured goes through a WireGuard endpoint (Cloudflare WARP or a user .conf).</summary>
    WireGuard,
}

public enum MethodKind { Direct, Fragment, Spoof, Desync, Tunnel }

/// <summary>
/// How a Discord name is sent in DPI mode: unchanged, TLS record split by sing-box (Strong: records also
/// in separate TCP segments), record split after a forged hello (sing-box tls_spoof, needs admin),
/// through DiscordRoute's own desync relay (<see cref="Desync"/> names a strategy), or through the tunnel.
/// </summary>
public sealed record BypassMethod(MethodKind Kind, bool Strong = false, string? Spoof = null, string? Desync = null)
{
    public static readonly BypassMethod Direct = new(MethodKind.Direct);
    public static readonly BypassMethod RecordSplit = new(MethodKind.Fragment);

    public string Name => Kind switch
    {
        MethodKind.Direct => "plain",
        MethodKind.Fragment => Strong ? "record+TCP split" : "record split",
        MethodKind.Spoof => $"forged hello ({Spoof})",
        MethodKind.Desync => $"desync {Desync}",
        _ => "tunnel",
    };
}

/// <summary>Exact names (no subdomains) that take another method than the rest of Discord.</summary>
public sealed record HostRoute(string[] Domains, BypassMethod Method);

/// <summary>
/// Builds a sing-box 1.14 config (format checked against the v1.14.9 tag: endpoints, rule actions,
/// new DNS server format; legacy inbound sniff fields are rejected by 1.14 and are not used).
///
/// Windows: only a SOCKS inbound on loopback is created (ProxiFyre captures Discord's processes):
/// no TUN, no routes, no system proxy, no DNS change, so sing-box leaves nothing behind if killed.
/// macOS (<see cref="Options.Tun"/> set): a TUN inbound is added that carries only Discord's address
/// ranges; its utun interface and routes belong to the sing-box process and vanish with it.
/// </summary>
public static class SingBoxConfig
{
    /// <summary>Registrable domains Discord's desktop client talks to (TLS SNI suffix match).</summary>
    public static readonly string[] DiscordDomains =
    [
        "discord.com", "discord.gg", "discord.media", "discordapp.com", "discordapp.net",
        "discord.co", "discord.gift", "discord.new", "discord.store", "discord.tools", "discord.dev",
        "discordcdn.com", "discordstatus.com", "dis.gd", "discord-activities.com", "discordactivities.com",
        "discordsays.com", "discordpartygames.com",
    ];

    public sealed record Options(
        RouteMode Mode,
        int SocksPort,
        string SocksUser,
        string SocksPassword,
        int ClashApiPort,
        string ClashApiSecret,
        string LogPath,
        WireGuardConfig? WireGuard = null,
        string? WireGuardEndpointIp = null,   // resolved peer IP; sing-box would need a resolver for a hostname
        bool FragmentAllTls = false,          // Dpi mode: fragment every captured TLS hello, not just Discord domains
        string LogLevel = "info",
        bool StrongFragment = false,          // Dpi mode: also send the TLS records as separate TCP segments (tls_fragment)
        string? DnsListen = null,             // serve DNS for the NRPT fix on this loopback IP, port 53
        string? SpoofSni = null,              // Dpi mode: forged ClientHello with this allowed name first (tls_spoof, needs admin)
        string? SpoofMethod = null,           // wrong-sequence | wrong-md5 | wrong-checksum | wrong-ack | wrong-timestamp
        string DohServer = "1.1.1.1",         // DoH resolver IP used in Dpi mode (Cloudflare or Google)
        TunOptions? Tun = null,               // macOS: capture by destination through a TUN (null on Windows)
        int DnsListenPort = 53,               // port of the DNS inbound (NRPT needs 53; macOS resolver files can name another)
        IReadOnlyList<HostRoute>? HostRoutes = null, // Dpi mode: per-name methods, checked before the rest of Discord
        BypassMethod? DefaultMethod = null,   // Dpi mode: method for the rest of Discord (null: from StrongFragment/SpoofSni)
        int RelayPort = 0,                    // DiscordRoute's desync relay (SOCKS5 on loopback), for Desync methods
        string? RelayPassword = null,
        bool UdpViaTunnel = false);           // Dpi mode: Discord's UDP (voice) through the tunnel, where the network drops it

    /// <summary>
    /// macOS capture: a TUN with auto_route limited to <paramref name="RouteAddresses"/>, so only those
    /// destinations enter sing-box and every other route stays as it is. <paramref name="Address"/> is the
    /// TUN's own point-to-point network (198.18.0.0/15 is reserved for benchmarks, so no LAN uses it).
    /// </summary>
    public sealed record TunOptions(IReadOnlyList<string> RouteAddresses, string Address = "198.18.0.1/30");

    public const string WgTag = "wg";
    public const string DirectTag = "direct";
    public const string SocksTag = "socks-in";
    public const string DnsTag = "dns-in";
    public const string TunTag = "tun-in";

    public static string Build(Options o)
    {
        if (o.Mode == RouteMode.WireGuard && (o.WireGuard is null || o.WireGuardEndpointIp is null))
            throw new ArgumentException("WireGuard mode needs a parsed config and a resolved endpoint IP");
        if (o.Tun is { RouteAddresses.Count: 0 })
            throw new ArgumentException("a TUN without route addresses would capture nothing");

        var rules = new JsonArray();
        if (o.DnsListen is not null)
            rules.Add(new JsonObject { ["inbound"] = DnsTag, ["action"] = "hijack-dns" });
        foreach (var r in new JsonArray
        {
            // Sniff first so domain rules can match the TLS SNI / QUIC / HTTP host of IP-only connections.
            new JsonObject { ["inbound"] = o.Tun is null ? (JsonNode)SocksTag : new JsonArray(SocksTag, TunTag), ["action"] = "sniff" },
        }.ToArray()) rules.Add(r!.DeepClone());

        JsonArray endpoints = [];
        JsonArray extraOutbounds = [];
        string final;
        JsonObject dns;

        if (o.Mode == RouteMode.Dpi)
        {
            // Names with their own method first (exact match), then the rest of Discord.
            var defaultMethod = o.DefaultMethod ?? (o.SpoofSni is not null
                ? new BypassMethod(MethodKind.Spoof, o.StrongFragment, o.SpoofMethod)
                : new BypassMethod(MethodKind.Fragment, o.StrongFragment));
            if (o.UdpViaTunnel)
                rules.Add(new JsonObject { ["network"] = "udp", ["action"] = "route", ["outbound"] = WgTag });
            foreach (var hr in o.HostRoutes ?? [])
                rules.Add(Apply(new JsonObject { ["domain"] = Strings(hr.Domains) }, hr.Method, o.SpoofSni));
            var fragment = new JsonObject();
            if (!o.FragmentAllTls) fragment["domain_suffix"] = Strings(DiscordDomains);
            else fragment["protocol"] = "tls";
            rules.Add(Apply(fragment, defaultMethod, o.SpoofSni));

            var methods = (o.HostRoutes ?? []).Select(h => h.Method).Append(defaultMethod).ToList();
            foreach (var ob in DesyncOutbounds(methods, o.RelayPort, o.RelayPassword)) extraOutbounds.Add(ob);
            if (o.UdpViaTunnel || methods.Any(m => m.Kind == MethodKind.Tunnel))
            {
                if (o.WireGuard is null || o.WireGuardEndpointIp is null)
                    throw new ArgumentException("a tunnel method needs a parsed WireGuard config and a resolved endpoint IP");
                endpoints.Add(WireGuardEndpoint(o.WireGuard, o.WireGuardEndpointIp));
            }
            final = DirectTag;
            dns = DohDns(o.DohServer);
        }
        else
        {
            endpoints.Add(WireGuardEndpoint(o.WireGuard!, o.WireGuardEndpointIp!));
            final = WgTag;
            // Fail-closed by construction: there is no rule to "direct", so if the tunnel is down
            // Discord's connections fail instead of leaking to the ISP.
            dns = new JsonObject
            {
                ["servers"] = new JsonArray { new JsonObject { ["type"] = "udp", ["tag"] = "dns-wg", ["server"] = "1.1.1.1", ["detour"] = WgTag } },
                ["final"] = "dns-wg",
            };
        }

        var root = new JsonObject
        {
            ["log"] = new JsonObject { ["level"] = o.LogLevel, ["output"] = o.LogPath, ["timestamp"] = true },
            ["dns"] = dns,
            ["inbounds"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "socks",
                    ["tag"] = SocksTag,
                    ["listen"] = "127.0.0.1",
                    ["listen_port"] = o.SocksPort,
                    ["users"] = new JsonArray { new JsonObject { ["username"] = o.SocksUser, ["password"] = o.SocksPassword } },
                },
            },
            ["outbounds"] = new JsonArray(new JsonNode[] { new JsonObject { ["type"] = "direct", ["tag"] = DirectTag } }
                .Concat(extraOutbounds.Select(x => x!.DeepClone())).ToArray()),
            ["route"] = new JsonObject { ["rules"] = rules, ["final"] = final },
            ["experimental"] = new JsonObject
            {
                ["clash_api"] = new JsonObject
                {
                    ["external_controller"] = $"127.0.0.1:{o.ClashApiPort}",
                    ["secret"] = o.ClashApiSecret,
                },
            },
        };
        if (endpoints.Count > 0) root["endpoints"] = endpoints;
        if (o.Tun is not null)
        {
            // SOCKS stays too: the health monitor measures ping and loss through it.
            root["inbounds"]!.AsArray().Add(new JsonObject
            {
                ["type"] = "tun",
                ["tag"] = TunTag,
                ["address"] = new JsonArray(o.Tun.Address),
                ["auto_route"] = true,
                ["strict_route"] = false,
                ["route_address"] = new JsonArray(o.Tun.RouteAddresses.Select(a => (JsonNode)JsonValue.Create(a)!).ToArray()),
            });
            // sing-box's own connections must leave through the physical interface, not loop into the TUN.
            root["route"]!["auto_detect_interface"] = true;
        }
        if (o.DnsListen is not null)
            root["inbounds"]!.AsArray().Add(new JsonObject
            {
                ["type"] = "direct",
                ["tag"] = DnsTag,
                ["listen"] = o.DnsListen,
                ["listen_port"] = o.DnsListenPort,
            });
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>
    /// A short-lived sing-box that tries several methods at once, without ProxiFyre and without touching
    /// Discord: one SOCKS inbound per method (same login), each routed with that method whatever the
    /// destination. The planner fetches each Discord name through each inbound to pick per-name methods.
    /// </summary>
    public sealed record TrialOptions(
        IReadOnlyList<(int Port, BypassMethod Method)> Inbounds,
        string SocksUser,
        string SocksPassword,
        string LogPath,
        string DohServer = "1.1.1.1",
        int RelayPort = 0,
        string? RelayPassword = null,
        WireGuardConfig? WireGuard = null,
        string? WireGuardEndpointIp = null,
        string SpoofSni = "www.google.com");

    public static string BuildTrial(TrialOptions t)
    {
        var inbounds = new JsonArray();
        var rules = new JsonArray();
        var tags = new List<string>();
        for (int i = 0; i < t.Inbounds.Count; i++)
        {
            var tag = $"trial-{i}";
            tags.Add(tag);
            inbounds.Add(new JsonObject
            {
                ["type"] = "socks",
                ["tag"] = tag,
                ["listen"] = "127.0.0.1",
                ["listen_port"] = t.Inbounds[i].Port,
                ["users"] = new JsonArray { new JsonObject { ["username"] = t.SocksUser, ["password"] = t.SocksPassword } },
            });
        }
        rules.Add(new JsonObject { ["inbound"] = Strings(tags), ["action"] = "sniff" });
        for (int i = 0; i < t.Inbounds.Count; i++)
            rules.Add(Apply(new JsonObject { ["inbound"] = tags[i] }, t.Inbounds[i].Method, t.SpoofSni));

        var methods = t.Inbounds.Select(x => x.Method).ToList();
        var outbounds = new JsonArray { new JsonObject { ["type"] = "direct", ["tag"] = DirectTag } };
        foreach (var ob in DesyncOutbounds(methods, t.RelayPort, t.RelayPassword)) outbounds.Add(ob);
        var root = new JsonObject
        {
            ["log"] = new JsonObject { ["level"] = "info", ["output"] = t.LogPath, ["timestamp"] = true },
            ["dns"] = DohDns(t.DohServer),
            ["inbounds"] = inbounds,
            ["outbounds"] = outbounds,
            ["route"] = new JsonObject { ["rules"] = rules, ["final"] = DirectTag },
        };
        if (methods.Any(m => m.Kind == MethodKind.Tunnel))
        {
            if (t.WireGuard is null || t.WireGuardEndpointIp is null)
                throw new ArgumentException("a tunnel method needs a parsed WireGuard config and a resolved endpoint IP");
            root["endpoints"] = new JsonArray { WireGuardEndpoint(t.WireGuard, t.WireGuardEndpointIp) };
        }
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>Adds the route action for a method to a rule that already has its match fields.</summary>
    static JsonObject Apply(JsonObject rule, BypassMethod m, string? spoofSni)
    {
        if (m.Kind == MethodKind.Desync) rule["network"] = "tcp"; // the relay speaks SOCKS CONNECT only; QUIC falls back to TCP
        rule["action"] = "route";
        rule["outbound"] = m.Kind switch
        {
            MethodKind.Desync => DesyncTag(m.Desync!),
            MethodKind.Tunnel => WgTag,
            _ => DirectTag,
        };
        if (m.Kind is MethodKind.Fragment or MethodKind.Spoof)
        {
            rule["tls_record_fragment"] = true;
            if (m.Strong) rule["tls_fragment"] = true;
        }
        if (m.Kind == MethodKind.Spoof)
        {
            rule["tls_spoof"] = spoofSni ?? "www.google.com";
            if (m.Spoof is not null) rule["tls_spoof_method"] = m.Spoof;
        }
        return rule;
    }

    public static string DesyncTag(string strategy) => "desync-" + strategy;

    static IEnumerable<JsonObject> DesyncOutbounds(IEnumerable<BypassMethod> methods, int port, string? password)
    {
        var names = methods.Where(m => m.Kind == MethodKind.Desync).Select(m => m.Desync!).Distinct().ToList();
        if (names.Count > 0 && (port <= 0 || password is null))
            throw new ArgumentException("a desync method needs the relay's port and password");
        return names.Select(n => new JsonObject
        {
            ["type"] = "socks",
            ["tag"] = DesyncTag(n),
            ["server"] = "127.0.0.1",
            ["server_port"] = port,
            ["version"] = "5",
            ["username"] = n,          // the relay reads the strategy from the login name
            ["password"] = password,
        });
    }

    static JsonObject DohDns(string server) => new()
    {
        ["servers"] = new JsonArray { new JsonObject { ["type"] = "https", ["tag"] = "doh", ["server"] = server } },
        ["final"] = "doh",
    };

    static JsonObject WireGuardEndpoint(WireGuardConfig wg, string endpointIp)
    {
        var peer = wg.Peers[0];
        var peerNode = new JsonObject
        {
            ["address"] = endpointIp,
            ["port"] = peer.EndpointPort,
            ["public_key"] = peer.PublicKey,
            ["allowed_ips"] = Strings(peer.AllowedIps),
            ["persistent_keepalive_interval"] = peer.PersistentKeepalive ?? 25,
        };
        if (peer.PresharedKey is not null) peerNode["pre_shared_key"] = peer.PresharedKey;
        if (peer.Reserved is not null) peerNode["reserved"] = new JsonArray(peer.Reserved.Select(b => (JsonNode)JsonValue.Create((int)b)!).ToArray());
        return new JsonObject
        {
            ["type"] = "wireguard",
            ["tag"] = WgTag,
            ["system"] = false,                 // userspace stack: no adapter, no routes, no admin needed
            ["mtu"] = wg.Mtu ?? 1280,           // WARP needs 1280; sing-box default is 1408
            ["address"] = Strings(wg.Addresses),
            ["private_key"] = wg.PrivateKey,
            ["peers"] = new JsonArray { peerNode },
        };
    }

    static JsonArray Strings(IEnumerable<string> items) => new(items.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray());
}
