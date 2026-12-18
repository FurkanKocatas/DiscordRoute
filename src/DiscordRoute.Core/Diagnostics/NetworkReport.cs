using System.Net;
using System.Net.Sockets;
using System.Text;
using DiscordRoute.Core.Runtime;

namespace DiscordRoute.Core.Diagnostics;

/// <summary>
/// A shareable plain-text report of how the current network blocks Discord, for users on ISPs the
/// author cannot test. Runs unelevated from the app (not captured by the engine, so it sees the raw
/// ISP behaviour). Contains no IP address of the user: only the Cloudflare location code and the
/// address of the network's DNS server (usually the modem's local address or the ISP's resolver).
/// </summary>
public static class NetworkReport
{
    static string OsName => OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : "OS";

    static readonly string[] Hosts = ["discord.com", "gateway.discord.gg", "cdn.discordapp.com", "updates.discord.com", "latency.discord.media"];

    public static async Task<string> RunAsync(string appVersion, string? serviceSummary, Action<string>? progress, CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"DiscordRoute network check  v{appVersion}  {DateTime.Now:yyyy-MM-dd HH:mm}");
        sb.AppendLine($"{OsName} {Environment.OSVersion.Version}");
        sb.AppendLine($"Service: {serviceSummary ?? "not running"}");
        sb.AppendLine($"Cloudflare location: {await ColoAsync(ct)}");
        sb.AppendLine();

        progress?.Invoke("DNS");
        // The system resolver alone cannot show the network's DNS while DiscordRoute's DNS fix is on (it
        // then answers Discord names itself), so the network's DNS server is also asked directly.
        var fix = DnsFixActive();
        var server = DnsQuery.NetworkServers().FirstOrDefault();
        sb.AppendLine(server is null
            ? $"DNS vs DNS-over-HTTPS ({OsName} resolver; no DNS server found for this network):"
            : $"DNS vs DNS-over-HTTPS:    network DNS server {server}, asked directly | {OsName} resolver");
        var answers = new List<(string Host, string[] Doh)>();
        bool networkWrong = false, systemWrong = false;
        foreach (var h in Hosts)
        {
            string[] doh = [];
            try { doh = (await BlockingProbe.ResolveDohAsync(h, ct)).Order().ToArray(); }
            catch (Exception) when (!ct.IsCancellationRequested) { }
            answers.Add((h, doh));

            var (sysText, sysBad) = await SystemAnswerAsync(h, doh, ct);
            systemWrong |= sysBad;
            if (server is null) { sb.AppendLine($"  {h,-24} {sysText}"); continue; }
            var (netText, netBad) = await NetworkAnswerAsync(server, h, doh, ct);
            networkWrong |= netBad;
            sb.AppendLine($"  {h,-24} {netText,-30} | {sysText}");
        }
        sb.AppendLine(fix switch
        {
            true => $"  DiscordRoute DNS fix: active (the {OsName} resolver sends Discord names to DiscordRoute's DNS-over-HTTPS resolver)",
            false => "  DiscordRoute DNS fix: not active",
            null => "  DiscordRoute DNS fix: unknown",
        });
        var dohLine = new List<string>();
        foreach (var s in BlockingProbe.DohServers)
        {
            try { dohLine.Add($"{s} {((await BlockingProbe.ResolveDohAsync("discord.com", ct, s)).Length > 0 ? "ok" : "empty")}"); }
            catch (Exception) when (!ct.IsCancellationRequested) { dohLine.Add($"{s} FAIL"); }
        }
        sb.AppendLine("  DNS-over-HTTPS: " + string.Join(", ", dohLine));
        sb.AppendLine();

        sb.AppendLine("TLS to the real address:  plain | TCP split | record split | record+TCP split");
        sb.AppendLine("  (each name on its own Discord address; splits are tried before plain)");
        var ips = PickAddresses(answers);
        // The control runs before and after: an unrelated name that reached discord.com's address before
        // the blocked attempts and not after them means the network cuts the address itself off for a while.
        TlsResult? ctlBefore = null, ctlAfter = null;
        if (ips.TryGetValue("discord.com", out var dip)) ctlBefore = await BlockingProbe.CheckTlsAsync("example.com", dip, TlsMode.Plain, ct);
        int blocked = 0, fixedRecord = 0, fixedStrong = 0;
        var notFixed = new List<string>();
        foreach (var (h, ip) in ips)
        {
            progress?.Invoke(h);
            var res = new TlsResult[TestOrder.Length];
            foreach (var m in TestOrder) res[(int)m] = await BlockingProbe.CheckTlsAsync(h, ip, m, ct);
            sb.AppendLine($"  {h,-24} " + string.Join("  ", res.Select(r => r.Ok ? "OK  " : "FAIL")) + $"   {ip}");
            foreach (var g in res.Where(r => !r.Ok).GroupBy(r => Short(r.Detail)))
                sb.AppendLine($"      {string.Join(", ", g.Select(r => ModeName(r.Mode)))}: {g.Key}");
            if (!res[(int)TlsMode.Plain].Ok)
            {
                blocked++;
                if (res[(int)TlsMode.RecordSplitAtSni].Ok) fixedRecord++;
                else if (res[(int)TlsMode.RecordAndTcpSplit].Ok) fixedStrong++;
                else notFixed.Add(h);
            }
        }
        if (dip is not null)
        {
            ctlAfter = await BlockingProbe.CheckTlsAsync("example.com", dip, TlsMode.Plain, ct);
            sb.AppendLine($"  control (discord.com's address, other name): before {Ctl(ctlBefore)}, after {Ctl(ctlAfter)}");
        }
        progress?.Invoke("voice");
        sb.AppendLine($"  WARP endpoint 162.159.192.1:2408/udp: {await UdpReachableNote(ct)}");
        // Voice: Discord's region servers answer the voice IP discovery packet (the answer's address is not read).
        bool? voiceOk = null;
        try
        {
            var voice = await VoiceProbe.CheckAsync(ct);
            if (voice.Count > 0) voiceOk = voice.Any(v => v.Ok);
            sb.AppendLine($"  Voice UDP {VoiceProbe.Port} (Discord region servers): " +
                (voice.Count == 0 ? "no regions listed" : string.Join(", ", voice.Select(v => $"{v.Region} {v.Ip} " + (v.Ok ? $"OK {v.Ms:F0} ms" : "no answer")))));
        }
        catch (Exception e) when (!ct.IsCancellationRequested) { sb.AppendLine("  Voice UDP: not checked: " + Short(e.GetBaseException().Message)); }
        sb.AppendLine();

        // What the service's own relay would use for each name: the first strategy, lightest first, that completes a handshake.
        sb.AppendLine("DiscordRoute's own methods (first that works, lightest first):");
        foreach (var (h, ip) in ips)
        {
            progress?.Invoke(h);
            var failed = new List<string>();
            string? works = null;
            foreach (var s in Desync.DesyncStrategy.Catalog)
            {
                var r = await BlockingProbe.CheckTlsAsync(h, ip, s, ct, timeoutSeconds: 5);
                if (r.Ok) { works = s.Name; break; }
                failed.Add($"{s.Name}: {r.Detail.Split(':')[0]}");
            }
            sb.AppendLine($"  {h,-24} {works ?? "none"}" + (failed.Count > 0 ? $"   (failed {string.Join(", ", failed)})" : ""));
        }
        sb.AppendLine();

        sb.AppendLine("Verdict:");
        if (blocked == 0) sb.AppendLine("  Discord is not blocked by TLS filtering here.");
        else if (fixedRecord == blocked) sb.AppendLine("  DPI bypass works (TLS record split).");
        else if (fixedRecord + fixedStrong == blocked) sb.AppendLine("  DPI bypass works (record split sent as separate TCP segments).");
        else sb.AppendLine($"  Simple splitting does not get through for {string.Join(", ", notFixed)}: the app tries its other methods for each server automatically (see DiscordRoute's own methods above, and forged hellos); for a server none reaches, a WireGuard/WARP profile is needed.");
        if (ControlVerdict(ctlBefore?.Ok, ctlAfter?.Ok) is { } cv) sb.AppendLine(cv);
        if (voiceOk == false) sb.AppendLine("  Discord voice's UDP got no answer here: voice may need the tunnel (a WireGuard profile).");
        sb.AppendLine(DnsVerdict(server is not null, networkWrong, systemWrong, fix));
        return sb.ToString();
    }

    /// <summary>Execution order: the splits first, so a cut-off triggered by the plain (blocked) hello cannot spoil them.</summary>
    static readonly TlsMode[] TestOrder = [TlsMode.RecordSplitAtSni, TlsMode.RecordAndTcpSplit, TlsMode.TcpSplit, TlsMode.Plain];

    static string ModeName(TlsMode m) => m switch
    {
        TlsMode.Plain => "plain",
        TlsMode.TcpSplit => "TCP split",
        TlsMode.RecordSplitAtSni => "record split",
        _ => "record+TCP split",
    };

    static string Ctl(TlsResult? r) => r is null ? "not run" : r.Ok ? "OK" : "FAIL " + Short(r.Detail);

    /// <summary>
    /// One address per name, each different where the answers allow: discord.com and updates.discord.com
    /// share their addresses, and testing both on one address mixed a name filter with an address cut-off.
    /// </summary>
    public static Dictionary<string, IPAddress> PickAddresses(IEnumerable<(string Host, string[] Doh)> answers)
    {
        var used = new HashSet<string>();
        var picked = new Dictionary<string, IPAddress>();
        foreach (var (host, doh) in answers)
        {
            if (doh.Length == 0) continue;
            var ip = doh.FirstOrDefault(a => !used.Contains(a)) ?? doh[0];
            used.Add(ip);
            picked[host] = IPAddress.Parse(ip);
        }
        return picked;
    }

    /// <summary>The verdict line for the control (an unrelated name on discord.com's address), or null when it says nothing.</summary>
    public static string? ControlVerdict(bool? before, bool? after) => (before, after) switch
    {
        (true, false) => "  After the blocked attempts the network cut off the Discord address itself for a while (an unrelated name failed too):"
                         + " Discord's own retries can keep its servers unreachable.",
        (false, _) => "  The Discord address did not answer even for an unrelated name: an address block, or a cut-off from earlier attempts"
                      + " (close Discord, wait a few minutes and run the check again).",
        _ => null,
    };

    /// <summary>The DNS line of the verdict, from what the network's server and the system resolver answered.</summary>
    public static string DnsVerdict(bool networkAsked, bool networkWrong, bool systemWrong, bool? fixActive)
    {
        if (!networkWrong && !systemWrong) return "  DNS answers are correct.";
        if (networkWrong && !systemWrong && fixActive == true)
            return "  The network's DNS server gives wrong answers for Discord; DiscordRoute's DNS fix is active and corrects them.";
        if (networkWrong && !systemWrong)
            return $"  The network's DNS server gives wrong answers for Discord, but the {OsName} resolver answers correctly (encrypted DNS or another resolver is set).";
        if (fixActive == true)
            return $"  The {OsName} resolver still gives wrong answers for Discord although the DNS fix is active: please send this report.";
        return $"  The {OsName} resolver gives wrong answers for Discord: the DNS fix is needed (DiscordRoute applies it by itself while routing is on)."
               + (networkAsked && !networkWrong ? " The network's DNS server itself answered correctly." : "");
    }

    /// <summary>"ok", "WRONG a.b.c.d" and the like, compared with DNS-over-HTTPS; bad = Discord would get a wrong or no address.</summary>
    public static (string Text, bool Bad) Compare(string[] answers, string[] doh)
    {
        if (doh.Length == 0) return ("not compared (DNS-over-HTTPS failed)", false);
        if (answers.Length == 0) return ("no address", true);
        // CDN answers rotate: any overlap counts as agreement, disjoint sets as a wrong answer.
        return answers.Intersect(doh).Any() ? ("ok", false) : ($"WRONG {string.Join(",", answers.Take(2))}", true);
    }

    static async Task<(string, bool)> SystemAnswerAsync(string host, string[] doh, CancellationToken ct)
    {
        try { return Compare((await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct)).Select(a => a.ToString()).ToArray(), doh); }
        catch (SocketException e) { return ("error: " + Short(e.Message), doh.Length > 0); }
    }

    static async Task<(string, bool)> NetworkAnswerAsync(IPAddress server, string host, string[] doh, CancellationToken ct)
    {
        try
        {
            var a = await DnsQuery.QueryAsync(server, host, ct);
            return a.Rcode == 0 ? Compare(a.Addresses, doh) : (a.RcodeName, doh.Length > 0);
        }
        catch (TimeoutException) { return ("no answer", doh.Length > 0); }
        catch (Exception e) when (e is SocketException or InvalidDataException) { return ("error: " + Short(e.Message), doh.Length > 0); }
    }

    /// <summary>Whether DiscordRoute's Discord-only DNS rules are in place (null: cannot tell here).</summary>
    static bool? DnsFixActive()
    {
        try
        {
            if (OperatingSystem.IsWindows()) return DnsPolicy.IsApplied();
            if (OperatingSystem.IsMacOS())
            {
                const string file = "/etc/resolver/discord.com";
                return File.Exists(file) && File.ReadLines(file).FirstOrDefault()?.StartsWith("# DiscordRoute", StringComparison.Ordinal) == true;
            }
            return null;
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    static async Task<string> ColoAsync(CancellationToken ct)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            var t = await http.GetStringAsync("https://www.cloudflare.com/cdn-cgi/trace", ct);
            var colo = t.Split('\n').FirstOrDefault(l => l.StartsWith("colo=", StringComparison.Ordinal))?[5..].Trim();
            var loc = t.Split('\n').FirstOrDefault(l => l.StartsWith("loc=", StringComparison.Ordinal))?[4..].Trim();
            return $"{colo} ({loc})";
        }
        catch (Exception e) when (!ct.IsCancellationRequested) { return "unknown: " + Short(e.GetBaseException().Message); }
    }

    /// <summary>WireGuard does not answer unauthenticated packets, so only "sendable" can be reported.</summary>
    static async Task<string> UdpReachableNote(CancellationToken ct)
    {
        try
        {
            using var u = new UdpClient();
            u.Connect("162.159.192.1", 2408);
            await u.SendAsync(new byte[] { 1 }, ct);
            return "packets can be sent (handshake not tested)";
        }
        catch (Exception e) when (!ct.IsCancellationRequested) { return "send failed: " + Short(e.GetBaseException().Message); }
    }

    static string Short(string s) => s.Length > 90 ? s[..90] + "..." : s;
}
