using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace DiscordRoute.Core.Engines;

/// <summary>
/// Destination ranges routed into the macOS TUN. macOS has no per-process capture without a Network
/// Extension, so Discord is selected by where it connects: the Cloudflare block its names resolve to,
/// plus the /24 of every IPv4 address a Discord host name resolves to over DoH at start.
/// Other traffic to these ranges enters the TUN too, but leaves unchanged: only Discord SNIs are fragmented.
/// </summary>
public static class DiscordRoutes
{
    /// <summary>Every answer for Discord's names observed in December 2026 lies in this block.</summary>
    public static readonly string[] Base = ["162.159.128.0/20"];

    /// <summary>
    /// Voice, only with "route voice" or WireGuard: Discord's voice regions on Cloudflare (every address
    /// latency.discord.media/rtc listed in December 2026). Voice servers elsewhere (some regions are on
    /// Google Cloud) cannot be told apart by destination and keep the native path.
    /// </summary>
    public static readonly string[] VoiceBase = ["104.29.0.0/16"];

    /// <summary>Never routed: Cloudflare WARP endpoints (routing them into the TUN would loop in WireGuard mode).</summary>
    public static readonly string[] Never = ["162.159.192.0/24"];

    /// <summary>
    /// Names resolved at start. Voice (*.discord.media) is deliberately absent: its UDP stays on the
    /// native path unless "route voice" is on.
    /// </summary>
    public static readonly string[] Hosts =
    [
        "discord.com", "gateway.discord.gg", "discord.gg", "discordapp.com", "cdn.discordapp.com",
        "media.discordapp.net", "images-ext-1.discordapp.net", "updates.discord.com", "dl.discordapp.net",
        "status.discord.com", "remote-auth-gateway.discord.gg", "discord.co", "discordcdn.com",
    ];

    /// <summary>
    /// Resolves <see cref="Hosts"/> with <paramref name="resolve"/> (DoH) and returns the ranges to route.
    /// With <paramref name="voiceIps"/> (voice routed), <see cref="VoiceBase"/> and the /24 of each given
    /// voice address are added too. Unresolvable names are skipped.
    /// </summary>
    public static async Task<IReadOnlyList<string>> BuildAsync(Func<string, CancellationToken, Task<string[]>> resolve, CancellationToken ct,
        IEnumerable<string>? voiceIps = null)
    {
        var answers = new List<string>();
        foreach (var host in Hosts)
        {
            try { answers.AddRange(await resolve(host, ct)); }
            catch (Exception) when (!ct.IsCancellationRequested) { }
        }
        if (voiceIps is null) return Compute(answers);
        return Compute(answers.Concat(voiceIps), VoiceBase);
    }

    /// <summary>Voice region addresses from Discord's own region list (latency.discord.media/rtc); empty when unreachable.</summary>
    public static async Task<string[]> VoiceRegionIpsAsync(HttpClient http, CancellationToken ct)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(await http.GetStringAsync("https://latency.discord.media/rtc", ct));
            return doc.RootElement.EnumerateArray()
                .SelectMany(r => r.TryGetProperty("ips", out var ips) ? ips.EnumerateArray().Select(i => i.GetString() ?? "") : [])
                .Where(i => i.Length > 0).ToArray();
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return []; }
    }

    /// <summary>
    /// <see cref="Base"/> plus the /24 of each public IPv4 answer not already covered, minus anything in
    /// <see cref="Never"/>. Sorted, no duplicates.
    /// </summary>
    public static IReadOnlyList<string> Compute(IEnumerable<string> answers, IEnumerable<string>? extraBase = null)
    {
        var ranges = Base.Concat(extraBase ?? []).Select(Parse).ToList();
        var never = Never.Select(Parse).ToList();
        foreach (var a in answers)
        {
            if (!IPAddress.TryParse(a, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork) continue;
            var v = ToUInt(ip);
            if (!IsPublic(v) || never.Any(n => Contains(n, v)) || ranges.Any(r => Contains(r, v))) continue;
            ranges.Add((v & 0xFFFFFF00u, 24));
        }
        return ranges.OrderBy(r => r.Net).ThenBy(r => r.Bits).Select(Format).Distinct().ToList();
    }

    /// <summary>True when <paramref name="ip"/> falls in one of <paramref name="cidrs"/>.</summary>
    public static bool Covers(IEnumerable<string> cidrs, IPAddress ip) =>
        ip.AddressFamily == AddressFamily.InterNetwork && cidrs.Select(Parse).Any(r => Contains(r, ToUInt(ip)));

    static (uint Net, int Bits) Parse(string cidr)
    {
        var parts = cidr.Split('/');
        var bits = int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture);
        return (ToUInt(IPAddress.Parse(parts[0])) & Mask(bits), bits);
    }

    static string Format((uint Net, int Bits) r)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, r.Net);
        return $"{new IPAddress(b)}/{r.Bits}";
    }

    static uint Mask(int bits) => bits == 0 ? 0 : uint.MaxValue << (32 - bits);
    static bool Contains((uint Net, int Bits) r, uint v) => (v & Mask(r.Bits)) == r.Net;
    static uint ToUInt(IPAddress ip) => BinaryPrimitives.ReadUInt32BigEndian(ip.GetAddressBytes());

    /// <summary>Excludes private, loopback, link-local, carrier-grade NAT, benchmark, multicast and reserved space.</summary>
    static bool IsPublic(uint v) =>
        !new[] { "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16", "172.16.0.0/12",
                 "192.168.0.0/16", "198.18.0.0/15", "224.0.0.0/3" }.Select(Parse).Any(r => Contains(r, v));
}
