using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using DiscordRoute.Core.Engines;

namespace DiscordRoute.Core.Runtime;

/// <summary>
/// Discord-only DNS fix through the Windows Name Resolution Policy Table (NRPT).
/// Turkish ISP resolvers answer Discord names with a block page address (195.175.254.2); sing-box
/// cannot redial a sniffed name, so the address Discord connects to must be right from the start.
/// The NRPT sends only Discord's domains to <see cref="ResolverIp"/> (a DNS inbound of sing-box that
/// resolves over DoH, or through the tunnel). Adapter DNS and every other name are untouched.
/// Rules carry the comment "DiscordRoute" and are removed on stop, at service start and on uninstall.
/// </summary>
public static class DnsPolicy
{
    public const string Tag = "DiscordRoute";
    /// <summary>Loopback address for sing-box's DNS inbound (port 53, which NRPT requires).</summary>
    public static readonly IPAddress ResolverIp = IPAddress.Parse("127.0.0.53");

    /// <summary>Namespaces: each Discord registrable domain and its subdomains.</summary>
    public static IEnumerable<string> Namespaces =>
        SingBoxConfig.DiscordDomains.SelectMany(d => new[] { d, "." + d });

    /// <summary>True when the local resolver address can take port 53 (another DNS server may hold it).</summary>
    public static bool ResolverPortFree()
    {
        try
        {
            using var u = new UdpClient(new IPEndPoint(ResolverIp, 53));
            using var t = new TcpListener(ResolverIp, 53);
            t.Start(); t.Stop();
            return true;
        }
        catch (SocketException) { return false; }
    }

    /// <summary>
    /// Compares what the system resolver returns for discord.com with DoH. Disjoint answers mean the resolver
    /// lies (poisoning). Null when DoH itself fails (cannot judge).
    /// </summary>
    public static async Task<bool?> SystemDnsPoisonedAsync(CancellationToken ct, string dohServer = "1.1.1.1")
    {
        string[] doh;
        try { doh = await Diagnostics.BlockingProbe.ResolveDohAsync("discord.com", ct, dohServer); }
        catch (Exception) when (!ct.IsCancellationRequested) { return null; }
        if (doh.Length == 0) return null;
        try
        {
            var sys = (await Dns.GetHostAddressesAsync("discord.com", AddressFamily.InterNetwork, ct)).Select(a => a.ToString());
            return !sys.Intersect(doh).Any();
        }
        catch (SocketException) { return true; } // resolver refuses Discord: treat as blocked
    }

    [SupportedOSPlatform("windows")]
    public static void Apply(string nameServer)
    {
        Remove();
        var ns = string.Join(",", Namespaces.Select(n => $"'{n}'"));
        RunPowerShell($"Add-DnsClientNrptRule -Namespace {ns} -NameServers '{nameServer}' -Comment '{Tag}' -DisplayName '{Tag}' | Out-Null; Clear-DnsClientCache");
    }

    [SupportedOSPlatform("windows")]
    public static void Remove() =>
        RunPowerShell($"Get-DnsClientNrptRule | Where-Object {{ $_.Comment -eq '{Tag}' }} | ForEach-Object {{ Remove-DnsClientNrptRule -Name $_.Name -Force }}; Clear-DnsClientCache");

    [SupportedOSPlatform("windows")]
    public static bool IsApplied()
    {
        var o = RunPowerShell($"@(Get-DnsClientNrptRule | Where-Object {{ $_.Comment -eq '{Tag}' }}).Count");
        return int.TryParse(o.Trim(), out var n) && n > 0;
    }

    [SupportedOSPlatform("windows")]
    static string RunPowerShell(string command)
    {
        var psi = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", command }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit(30000);
        if (p.ExitCode != 0 && !string.IsNullOrWhiteSpace(err)) throw new InvalidOperationException("NRPT: " + err.Trim());
        return output;
    }
}
