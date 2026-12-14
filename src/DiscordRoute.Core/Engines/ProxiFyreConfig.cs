using System.Text.Json;
using System.Text.Json.Nodes;

namespace DiscordRoute.Core.Engines;

/// <summary>
/// Builds ProxiFyre 2.10 app-config.json (schema: docs/configuration.md at tag v2.10.0).
///
/// Matching rules that matter here (app_match_pattern.h):
///   * a bare name matches the whole file name ("Discord" = Discord.exe, not MyDiscord.exe)
///   * a path WITHOUT wildcards is a case-insensitive substring of the full image path
///   * excludes are substrings and override every rule
/// We list each Discord install root as a plain path ending in '\', which covers every
/// app-x.y.z version, Update.exe and any helper Discord ships, survives Discord updates without a
/// config change, and cannot catch an unrelated Update.exe or our own discordroute.exe.
/// </summary>
public static class ProxiFyreConfig
{
    public sealed record Rule(
        IReadOnlyList<string> AppPaths,
        int SocksPort,
        string Username,
        string Password,
        bool Tcp,
        bool Udp);

    public static string Build(Rule rule, IReadOnlyList<string> excludes, string logLevel = "Info")
    {
        if (rule.AppPaths.Count == 0) throw new ArgumentException("no Discord install paths to capture");
        if (!rule.Tcp && !rule.Udp) throw new ArgumentException("capture needs TCP, UDP or both");

        var protocols = new JsonArray();
        if (rule.Tcp) protocols.Add("TCP");
        if (rule.Udp) protocols.Add("UDP");

        var root = new JsonObject
        {
            ["logLevel"] = logLevel,
            // LAN stays direct: Discord's local RPC/overlay and LAN game streaming are not tunneled.
            ["bypassLan"] = true,
            ["proxies"] = new JsonArray
            {
                new JsonObject
                {
                    ["id"] = "discord",
                    ["appNames"] = new JsonArray(rule.AppPaths.Select(p => (JsonNode)JsonValue.Create(EnsureTrailingSlash(p))!).ToArray()),
                    ["socks5ProxyEndpoint"] = $"127.0.0.1:{rule.SocksPort}",
                    ["username"] = rule.Username,
                    ["password"] = rule.Password,
                    ["socks5Transport"] = "TCP",
                    ["supportedProtocols"] = protocols,
                    ["supportedAddressFamilies"] = new JsonArray("IPv4", "IPv6"),
                },
            },
            ["excludes"] = new JsonArray(excludes.Select(e => (JsonNode)JsonValue.Create(e)!).ToArray()),
            // Discord resolves through the Windows DNS client (svchost), not its own process, so
            // per-process DNS capture would not see it anyway. Keep DNS direct.
            ["dns"] = new JsonObject { ["mode"] = "Direct" },
        };
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>Folders get a trailing backslash (prefix match); executables and bare file names stay as they are.</summary>
    static string EnsureTrailingSlash(string p) =>
        !p.Contains('\\') || p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || p.EndsWith('\\') ? p : p + "\\";
}
