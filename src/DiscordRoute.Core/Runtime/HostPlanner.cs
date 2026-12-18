using DiscordRoute.Core.Desync;
using DiscordRoute.Core.Engines;
using DiscordRoute.Core.Health;

namespace DiscordRoute.Core.Runtime;

/// <summary>The names Discord needs to log in, connect, load media and update; each gets its own method.</summary>
public static class DiscordHosts
{
    public static readonly string[] Critical = ["discord.com", "gateway.discord.gg", "cdn.discordapp.com", "updates.discord.com", "dl.discordapp.net"];

    /// <summary>What is fetched to test a name: any HTTP answer means the TLS handshake got through.</summary>
    public static string Url(string host) => host == "discord.com" ? "https://discord.com/api/v9/gateway" : $"https://{host}/";
}

/// <summary>The method picked for one name, and what failed before it (for the log and the report).</summary>
public sealed record HostChoice(string Host, BypassMethod? Method, IReadOnlyList<string> Failed);

/// <summary>
/// Per-name choice of the lightest method that gets a TLS handshake through: networks differ, and so can
/// names on one network (on Superonline a record split got discord.com through but not updates.discord.com,
/// although both share Cloudflare addresses).
/// </summary>
public static class HostPlanner
{
    static readonly string[] SpoofMethods = ["wrong-sequence", "wrong-md5", "wrong-checksum"];

    /// <summary>
    /// Lightest first: unchanged (only where Discord is not blocked), sing-box's record split, the same with
    /// TCP segments, DiscordRoute's own desync strategies (socket only), sing-box's forged hellos (raw
    /// packets, admin), then the tunnel when a WireGuard profile is set.
    /// </summary>
    public static IReadOnlyList<BypassMethod> Ladder(bool notBlocked, bool canSpoof, bool hasTunnel)
    {
        var l = new List<BypassMethod>();
        if (notBlocked) l.Add(BypassMethod.Direct);
        l.Add(BypassMethod.RecordSplit);
        l.Add(new BypassMethod(MethodKind.Fragment, Strong: true));
        l.AddRange(DesyncStrategy.Catalog.Select(s => new BypassMethod(MethodKind.Desync, Desync: s.Name)));
        if (canSpoof) l.AddRange(SpoofMethods.Select(m => new BypassMethod(MethodKind.Spoof, Strong: m == "wrong-sequence", Spoof: m)));
        if (hasTunnel) l.Add(new BypassMethod(MethodKind.Tunnel));
        return l;
    }

    /// <summary>
    /// For each name, tries the method the previous name ended on first (it usually works for the next one
    /// too, and every failed try is one more blocked hello the network may punish), then the ladder in order.
    /// </summary>
    public static async Task<IReadOnlyList<HostChoice>> ChooseAsync(IReadOnlyList<string> hosts, IReadOnlyList<BypassMethod> ladder,
        Func<string, int, CancellationToken, Task<HostCheck>> check, Action<string> log, CancellationToken ct)
    {
        var choices = new List<HostChoice>();
        int last = -1;
        foreach (var host in hosts)
        {
            var failed = new List<string>();
            BypassMethod? chosen = null;
            var order = last >= 0 ? new[] { last }.Concat(Enumerable.Range(0, ladder.Count).Where(i => i != last)) : Enumerable.Range(0, ladder.Count);
            foreach (var i in order)
            {
                var r = await check(host, i, ct);
                if (r.Ok) { chosen = ladder[i]; last = i; break; }
                failed.Add($"{ladder[i].Name}: {Short(r.Error)}");
            }
            log($"Method for {host}: {chosen?.Name ?? "none works"}" + (failed.Count > 0 ? $" (failed: {string.Join("; ", failed)})" : ""));
            choices.Add(new HostChoice(host, chosen, failed));
        }
        return choices;
    }

    /// <summary>
    /// Turns the choices into the engine's routes: discord.com's method for all of Discord, and an exact-name
    /// route for each name that needs something else. A name nothing reached keeps the default (best effort).
    /// </summary>
    public static (BypassMethod Default, IReadOnlyList<HostRoute> Routes) Routes(IReadOnlyList<HostChoice> choices)
    {
        var def = choices.FirstOrDefault(c => c.Host == "discord.com")?.Method ?? BypassMethod.RecordSplit;
        var routes = choices.Where(c => c.Method is not null && c.Method != def)
            .GroupBy(c => c.Method!)
            .Select(g => new HostRoute(g.Select(c => c.Host).ToArray(), g.Key))
            .ToList();
        return (def, routes);
    }

    static string Short(string? s) => s is null ? "no answer" : s.Length > 60 ? s[..60] + "..." : s;
}
