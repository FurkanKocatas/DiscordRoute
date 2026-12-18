using System.Net;
using DiscordRoute.Core.Diagnostics;
using DiscordRoute.Core.Engines;

namespace DiscordRoute.Core.Runtime;

/// <summary>
/// Automatic mode's decision, shared by the Windows service and the macOS daemon: DoH server, DNS
/// poisoning check, then the lightest bypass that gets a Discord TLS handshake through.
/// </summary>
public static class RoutePlanner
{
    /// <summary>What the network check decided for this run.</summary>
    public sealed record Plan(RouteMode Mode, bool Udp, bool FragmentAll, bool StrongFragment, bool? DnsPoisoned, string Detail,
        string DohServer = "1.1.1.1", bool NeedsLadder = false, bool NotBlocked = false);

    /// <summary>
    /// Picks a reachable DoH server, checks DNS (system resolver vs DoH), then in Automatic mode the
    /// lightest bypass that gets a Discord TLS handshake through: none, TLS record split, record split
    /// sent as separate TCP segments, the WireGuard profile if one is set, and otherwise the
    /// forged-hello ladder that is verified through the running engine.
    /// </summary>
    public static async Task<Plan> ChooseAsync(RouteSettings s, Action<string> log, CancellationToken ct)
    {
        var doh = await BlockingProbe.PickDohServerAsync(ct) ?? "1.1.1.1";
        log($"DoH server: {doh}");
        bool? poisoned = null;
        try { poisoned = await DnsPolicy.SystemDnsPoisonedAsync(ct, doh); }
        catch (Exception e) when (!ct.IsCancellationRequested) { log("DNS check failed: " + e.GetBaseException().Message); }

        bool hasWg = !string.IsNullOrEmpty(s.WireGuardConfPath) && File.Exists(s.WireGuardConfPath);
        switch (s.Mode)
        {
            case "wireguard" when hasWg: return new(RouteMode.WireGuard, true, false, false, poisoned, "All Discord traffic goes through WireGuard", doh);
            case "wireguard": return new(RouteMode.Dpi, s.RouteVoiceUdp, false, false, poisoned, "WireGuard profile missing: using DPI bypass", doh);
            case "dpi": return new(RouteMode.Dpi, s.RouteVoiceUdp, false, false, poisoned, "DPI bypass (direct connection)", doh);
        }

        if (s.ForceBypassLadder)
            return new(RouteMode.Dpi, s.RouteVoiceUdp, false, true, poisoned, "DPI bypass (forced ladder test)", doh, NeedsLadder: true);

        try
        {
            var ips = await BlockingProbe.ResolveDohAsync("discord.com", ct, doh);
            var ip = IPAddress.Parse(ips.First());
            var plain = await BlockingProbe.CheckTlsAsync("discord.com", ip, TlsMode.Plain, ct);
            if (plain.Ok) return new(RouteMode.Dpi, s.RouteVoiceUdp, false, false, poisoned, "Discord is not blocked here; DPI bypass kept on standby", doh, NotBlocked: true);
            var split = await BlockingProbe.CheckTlsAsync("discord.com", ip, TlsMode.RecordSplitAtSni, ct);
            if (split.Ok) return new(RouteMode.Dpi, s.RouteVoiceUdp, false, false, poisoned, "DPI bypass (direct connection)", doh);
            var strong = await BlockingProbe.CheckTlsAsync("discord.com", ip, TlsMode.RecordAndTcpSplit, ct);
            if (strong.Ok) return new(RouteMode.Dpi, s.RouteVoiceUdp, false, true, poisoned, "DPI bypass (direct connection)", doh);
            if (hasWg) return new(RouteMode.WireGuard, true, false, false, poisoned, "DPI bypass does not work here: using WireGuard", doh);
            return new(RouteMode.Dpi, s.RouteVoiceUdp, true, true, poisoned, "DPI bypass may not work on this network; add a WireGuard profile", doh, NeedsLadder: true);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            log("Network check failed, defaulting to DPI mode: " + e.GetBaseException().Message);
            return new(RouteMode.Dpi, s.RouteVoiceUdp, false, false, poisoned, "DPI bypass (direct connection)", doh);
        }
    }
}
