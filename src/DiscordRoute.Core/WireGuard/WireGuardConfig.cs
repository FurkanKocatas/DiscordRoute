using System.Globalization;
using System.Net;

namespace DiscordRoute.Core.WireGuard;

public sealed record WireGuardPeer(
    string PublicKey,
    string? PresharedKey,
    string EndpointHost,
    int EndpointPort,
    IReadOnlyList<string> AllowedIps,
    int? PersistentKeepalive,
    byte[]? Reserved);

/// <summary>
/// A standard wg-quick style .conf. Only the fields a userspace engine needs are kept;
/// wg-quick-only keys (PostUp, Table, SaveConfig...) are reported as ignored rather than silently dropped.
/// </summary>
public sealed record WireGuardConfig(
    string PrivateKey,
    IReadOnlyList<string> Addresses,
    IReadOnlyList<string> Dns,
    int? Mtu,
    IReadOnlyList<WireGuardPeer> Peers,
    IReadOnlyList<string> IgnoredKeys)
{
    public static WireGuardConfig Parse(string text)
    {
        string? section = null;
        string? privateKey = null;
        int? mtu = null;
        var addresses = new List<string>();
        var dns = new List<string>();
        var peers = new List<WireGuardPeer>();
        var ignored = new List<string>();
        Dictionary<string, string>? peer = null;

        void FlushPeer()
        {
            if (peer is null) return;
            peers.Add(BuildPeer(peer));
            // Keys a userspace engine cannot honour (e.g. WireSock's AllowedApps) are reported, not dropped silently.
            ignored.AddRange(peer.Keys.Where(k => !KnownPeerKeys.Contains(k)).Select(k => $"Peer.{k}"));
            peer = null;
        }

        int lineNo = 0;
        foreach (var raw in text.Split('\n'))
        {
            lineNo++;
            var line = raw.Split('#')[0].Trim();
            if (line.Length == 0) continue;

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                FlushPeer();
                section = line[1..^1].Trim().ToLowerInvariant();
                if (section == "peer") peer = new(StringComparer.OrdinalIgnoreCase);
                else if (section != "interface") throw new FormatException($"line {lineNo}: unknown section [{section}]");
                continue;
            }

            var eq = line.IndexOf('=');
            if (eq <= 0) throw new FormatException($"line {lineNo}: expected key = value");
            var key = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim();

            if (section == "interface")
            {
                switch (key.ToLowerInvariant())
                {
                    case "privatekey": privateKey = RequireKey(value, key, lineNo); break;
                    case "address": addresses.AddRange(SplitList(value).Select(a => NormalizePrefix(a, lineNo))); break;
                    case "dns": dns.AddRange(SplitList(value)); break;
                    case "mtu": mtu = int.Parse(value, CultureInfo.InvariantCulture); break;
                    default: ignored.Add($"Interface.{key}"); break;
                }
            }
            else if (section == "peer" && peer is not null)
            {
                // Merge repeated AllowedIPs lines instead of overwriting.
                if (peer.TryGetValue(key, out var existing) && key.Equals("AllowedIPs", StringComparison.OrdinalIgnoreCase))
                    peer[key] = existing + "," + value;
                else
                    peer[key] = value;
            }
            else throw new FormatException($"line {lineNo}: key outside a section");
        }
        FlushPeer();

        if (privateKey is null) throw new FormatException("[Interface] PrivateKey is missing");
        if (addresses.Count == 0) throw new FormatException("[Interface] Address is missing");
        if (peers.Count == 0) throw new FormatException("no [Peer] section");

        return new WireGuardConfig(privateKey, addresses, dns, mtu, peers, ignored);
    }

    static readonly HashSet<string> KnownPeerKeys = new(StringComparer.OrdinalIgnoreCase)
        { "PublicKey", "PresharedKey", "Endpoint", "AllowedIPs", "PersistentKeepalive", "Reserved" };

    static WireGuardPeer BuildPeer(Dictionary<string, string> kv)
    {
        string Get(string k) => kv.TryGetValue(k, out var v) ? v : throw new FormatException($"[Peer] {k} is missing");
        var (host, port) = SplitEndpoint(Get("Endpoint"));
        int? keepalive = kv.TryGetValue("PersistentKeepalive", out var ka) && ka != "off"
            ? int.Parse(ka, CultureInfo.InvariantCulture) : null;
        byte[]? reserved = kv.TryGetValue("Reserved", out var r) ? ParseReserved(r) : null;
        var allowed = kv.TryGetValue("AllowedIPs", out var a) ? SplitList(a).ToList() : ["0.0.0.0/0", "::/0"];
        return new WireGuardPeer(
            RequireKey(Get("PublicKey"), "PublicKey", 0),
            kv.TryGetValue("PresharedKey", out var psk) ? RequireKey(psk, "PresharedKey", 0) : null,
            host, port, allowed, keepalive, reserved);
    }

    /// <summary>Accepts "host:port", "[v6]:port" and "a.b.c.d:port".</summary>
    public static (string Host, int Port) SplitEndpoint(string ep)
    {
        if (ep.StartsWith('['))
        {
            var close = ep.IndexOf(']');
            if (close < 0 || close + 2 > ep.Length || ep[close + 1] != ':') throw new FormatException($"bad endpoint {ep}");
            return (ep[1..close], int.Parse(ep[(close + 2)..], CultureInfo.InvariantCulture));
        }
        var colon = ep.LastIndexOf(':');
        if (colon <= 0) throw new FormatException($"endpoint needs a port: {ep}");
        return (ep[..colon], int.Parse(ep[(colon + 1)..], CultureInfo.InvariantCulture));
    }

    /// <summary>Reserved bytes as "1,2,3" (decimal list) or base64 of 3 bytes (WARP client_id).</summary>
    public static byte[] ParseReserved(string s)
    {
        s = s.Trim();
        byte[] bytes = s.Contains(',')
            ? s.Split(',').Select(x => byte.Parse(x.Trim(), CultureInfo.InvariantCulture)).ToArray()
            : Convert.FromBase64String(s);
        if (bytes.Length != 3) throw new FormatException("Reserved must be exactly 3 bytes");
        return bytes;
    }

    static string RequireKey(string v, string name, int line)
    {
        try
        {
            if (Convert.FromBase64String(v).Length == 32) return v;
        }
        catch (FormatException) { }
        throw new FormatException($"line {line}: {name} is not a 32-byte base64 key");
    }

    static string NormalizePrefix(string a, int line)
    {
        var slash = a.IndexOf('/');
        var ipPart = slash < 0 ? a : a[..slash];
        if (!IPAddress.TryParse(ipPart, out var ip)) throw new FormatException($"line {line}: bad address {a}");
        if (slash >= 0) return a;
        return ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? a + "/128" : a + "/32";
    }

    static IEnumerable<string> SplitList(string v) =>
        v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
