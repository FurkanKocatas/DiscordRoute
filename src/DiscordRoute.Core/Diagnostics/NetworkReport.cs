using System.Net;
using System.Net.Sockets;
using System.Text;

namespace DiscordRoute.Core.Diagnostics;

/// <summary>
/// A shareable plain-text report of how the current network blocks Discord, for users on ISPs the
/// author cannot test. Runs unelevated from the app (not captured by the engine, so it sees the raw
/// ISP behaviour). Contains no IP address of the user: only the Cloudflare location code.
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
        sb.AppendLine($"DNS ({OsName} resolver vs DNS-over-HTTPS):");
        var ips = new Dictionary<string, IPAddress>();
        bool anyPoisoned = false;
        foreach (var h in Hosts)
        {
            var r = await BlockingProbe.CheckDnsAsync(h, ct);
            string verdict;
            if (r.Error is not null) verdict = "error: " + r.Error;
            else if (r.Agrees) verdict = "ok";
            else { verdict = $"WRONG ANSWER {string.Join(",", r.System.Take(2))} (poisoned)"; anyPoisoned = true; }
            sb.AppendLine($"  {h,-24} {verdict}");
            var pick = r.DoH.FirstOrDefault();
            if (pick is not null) ips[h] = IPAddress.Parse(pick);
        }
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
        sb.AppendLine(anyPoisoned
            ? $"  The {OsName} resolver gives wrong answers for Discord: the DNS fix is needed (applied automatically)."
            : "  DNS answers are correct.");
        return sb.ToString();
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
