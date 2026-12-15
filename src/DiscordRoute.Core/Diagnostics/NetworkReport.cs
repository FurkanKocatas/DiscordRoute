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
        var ips = new Dictionary<string, IPAddress>();
        bool networkWrong = false, systemWrong = false;
        foreach (var h in Hosts)
        {
            string[] doh = [];
            try { doh = (await BlockingProbe.ResolveDohAsync(h, ct)).Order().ToArray(); }
            catch (Exception) when (!ct.IsCancellationRequested) { }
            if (doh.Length > 0) ips[h] = IPAddress.Parse(doh[0]);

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
        int blocked = 0, fixedRecord = 0, fixedStrong = 0;
        foreach (var (h, ip) in ips)
        {
            progress?.Invoke(h);
            var res = new List<TlsResult>();
            foreach (var m in Enum.GetValues<TlsMode>()) res.Add(await BlockingProbe.CheckTlsAsync(h, ip, m, ct));
            sb.AppendLine($"  {h,-24} " + string.Join("  ", res.Select(r => r.Ok ? "OK  " : "FAIL")));
            if (!res[0].Ok)
            {
                blocked++;
                if (res[2].Ok) fixedRecord++;
                else if (res[3].Ok) fixedStrong++;
                sb.AppendLine($"      plain: {Short(res[0].Detail)}");
            }
        }
        if (ips.TryGetValue("discord.com", out var dip))
        {
            var ctl = await BlockingProbe.CheckTlsAsync("example.com", dip, TlsMode.Plain, ct);
            sb.AppendLine($"  control (Discord IP, other name): {(ctl.Ok ? "OK (no IP block)" : "FAIL " + Short(ctl.Detail))}");
        }
        progress?.Invoke("voice");
        sb.AppendLine($"  WARP endpoint 162.159.192.1:2408/udp: {await UdpReachableNote(ct)}");
        sb.AppendLine();

        sb.AppendLine("Verdict:");
        if (blocked == 0) sb.AppendLine("  Discord is not blocked by TLS filtering here.");
        else if (fixedRecord == blocked) sb.AppendLine("  DPI bypass works (TLS record split).");
        else if (fixedRecord + fixedStrong == blocked) sb.AppendLine("  DPI bypass works (record split sent as separate TCP segments).");
        else sb.AppendLine($"  Simple splitting does not get through for {blocked - fixedRecord - fixedStrong} host(s): the app tries forged-hello methods automatically; if those fail too, a WireGuard/WARP profile is needed.");
        sb.AppendLine(DnsVerdict(server is not null, networkWrong, systemWrong, fix));
        return sb.ToString();
    }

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
