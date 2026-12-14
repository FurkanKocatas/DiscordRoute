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

/// <summary>
/// Builds a sing-box 1.14 config (format checked against the v1.14.9 tag: endpoints, rule actions,
/// new DNS server format; legacy inbound sniff fields are rejected by 1.14 and are not used).
///
/// Only a SOCKS inbound on loopback is created: no TUN, no routes, no system proxy, no DNS change,
/// so sing-box leaves nothing behind if it is killed.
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
        string DohServer = "1.1.1.1");        // DoH resolver IP used in Dpi mode (Cloudflare or Google)

    public const string WgTag = "wg";
    public const string DirectTag = "direct";
    public const string SocksTag = "socks-in";
    public const string DnsTag = "dns-in";

    public static string Build(Options o)
    {
        if (o.Mode == RouteMode.WireGuard && (o.WireGuard is null || o.WireGuardEndpointIp is null))
            throw new ArgumentException("WireGuard mode needs a parsed config and a resolved endpoint IP");

        var rules = new JsonArray();
        if (o.DnsListen is not null)
            rules.Add(new JsonObject { ["inbound"] = DnsTag, ["action"] = "hijack-dns" });
        foreach (var r in new JsonArray
        {
            // Sniff first so domain rules can match the TLS SNI / QUIC / HTTP host of IP-only connections.
            new JsonObject { ["inbound"] = SocksTag, ["action"] = "sniff" },
        }.ToArray()) rules.Add(r!.DeepClone());

        JsonArray endpoints = [];
        string final;
        JsonObject dns;

        if (o.Mode == RouteMode.Dpi)
        {
            var fragment = new JsonObject
            {
                ["action"] = "route",
                ["outbound"] = DirectTag,
                ["tls_record_fragment"] = true,
            };
            if (o.StrongFragment) fragment["tls_fragment"] = true;
            if (o.SpoofSni is not null)
            {
                fragment["tls_spoof"] = o.SpoofSni;
                if (o.SpoofMethod is not null) fragment["tls_spoof_method"] = o.SpoofMethod;
            }
            if (!o.FragmentAllTls)
                fragment["domain_suffix"] = new JsonArray(DiscordDomains.Select(d => (JsonNode)JsonValue.Create(d)!).ToArray());
            else
                fragment["protocol"] = "tls";
            rules.Add(fragment);
            final = DirectTag;
            dns = new JsonObject
            {
                ["servers"] = new JsonArray { new JsonObject { ["type"] = "https", ["tag"] = "doh", ["server"] = o.DohServer } },
                ["final"] = "doh",
            };
        }
        else
        {
            var wg = o.WireGuard!;
            var peer = wg.Peers[0];
            var peerNode = new JsonObject
            {
                ["address"] = o.WireGuardEndpointIp,
                ["port"] = peer.EndpointPort,
                ["public_key"] = peer.PublicKey,
                ["allowed_ips"] = new JsonArray(peer.AllowedIps.Select(a => (JsonNode)JsonValue.Create(a)!).ToArray()),
                ["persistent_keepalive_interval"] = peer.PersistentKeepalive ?? 25,
            };
            if (peer.PresharedKey is not null) peerNode["pre_shared_key"] = peer.PresharedKey;
            if (peer.Reserved is not null) peerNode["reserved"] = new JsonArray(peer.Reserved.Select(b => (JsonNode)JsonValue.Create((int)b)!).ToArray());

            endpoints.Add(new JsonObject
            {
                ["type"] = "wireguard",
                ["tag"] = WgTag,
                ["system"] = false,                 // userspace stack: no adapter, no routes, no admin needed
                ["mtu"] = wg.Mtu ?? 1280,           // WARP needs 1280; sing-box default is 1408
                ["address"] = new JsonArray(wg.Addresses.Select(a => (JsonNode)JsonValue.Create(a)!).ToArray()),
                ["private_key"] = wg.PrivateKey,
                ["peers"] = new JsonArray { peerNode },
            });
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
            ["outbounds"] = new JsonArray { new JsonObject { ["type"] = "direct", ["tag"] = DirectTag } },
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
        if (o.DnsListen is not null)
            root["inbounds"]!.AsArray().Add(new JsonObject
            {
                ["type"] = "direct",
                ["tag"] = DnsTag,
                ["listen"] = o.DnsListen,
                ["listen_port"] = 53,
            });
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }
}
