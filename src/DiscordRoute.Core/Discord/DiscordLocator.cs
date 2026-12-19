using System.Diagnostics;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace DiscordRoute.Core.Discord;

/// <summary>One Discord desktop installation (Squirrel layout: root\Update.exe + root\app-x.y.z\Flavor.exe).</summary>
public sealed record DiscordInstall(
    string Flavor,          // Discord, DiscordPTB, DiscordCanary, DiscordDevelopment
    string Root,            // e.g. C:\Users\x\AppData\Local\Discord
    string? CurrentVersion, // newest app-x.y.z folder, null if none
    string? MainExe,        // full path of Flavor.exe in the newest app folder
    bool Uninstalled)       // Squirrel leaves a ".dead" marker after uninstall
{
    /// <summary>Path prefix that covers every process this install can spawn (all app-* versions, Update.exe, modules).</summary>
    public string PathPrefix => Root.TrimEnd('\\') + "\\";
}

public sealed record DiscordProcess(int Pid, string Name, string? Path, string? Flavor);

/// <summary>
/// Finds Discord installations for every local user profile and the processes running from them.
/// Works unelevated for the current user; a LocalSystem service sees all profiles.
/// </summary>
[SupportedOSPlatform("windows")]
public static class DiscordLocator
{
    public static readonly string[] Flavors = ["Discord", "DiscordPTB", "DiscordCanary", "DiscordDevelopment"];

    public static IReadOnlyList<DiscordInstall> FindInstalls() => FindInstalls(LocalAppDataDirs());

    internal static IReadOnlyList<DiscordInstall> FindInstalls(IEnumerable<string> localAppDataDirs)
    {
        var result = new List<DiscordInstall>();
        foreach (var localAppData in localAppDataDirs)
        {
            foreach (var flavor in Flavors)
            {
                var root = Path.Combine(localAppData, flavor);
                if (!File.Exists(Path.Combine(root, "Update.exe")))
                    continue;

                var dead = File.Exists(Path.Combine(root, ".dead"));
                var newest = Directory.EnumerateDirectories(root, "app-*")
                    .Select(d => (dir: d, ver: ParseVersion(Path.GetFileName(d)[4..])))
                    .Where(x => x.ver is not null && File.Exists(Path.Combine(x.dir, flavor + ".exe")))
                    .OrderByDescending(x => x.ver)
                    .FirstOrDefault();

                result.Add(new DiscordInstall(
                    flavor,
                    root,
                    newest.ver?.ToString(),
                    newest.dir is null ? null : Path.Combine(newest.dir, flavor + ".exe"),
                    Uninstalled: dead || newest.dir is null));
            }
        }
        return result;
    }

    /// <summary>Running processes whose image lives under any known Discord root (main, renderers, GPU, network utility, Update.exe).</summary>
    public static IReadOnlyList<DiscordProcess> FindProcesses(IReadOnlyList<DiscordInstall> installs)
    {
        var list = new List<DiscordProcess>();
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                string? path = TryGetPath(p);
                DiscordInstall? owner = path is null
                    ? null
                    : installs.FirstOrDefault(i => path.StartsWith(i.PathPrefix, StringComparison.OrdinalIgnoreCase));

                var byName = Flavors.Any(f => p.ProcessName.Equals(f, StringComparison.OrdinalIgnoreCase));
                if (owner is not null || byName)
                    list.Add(new DiscordProcess(p.Id, p.ProcessName, path, owner?.Flavor));
            }
        }
        return list;
    }

    /// <summary>
    /// QueryFullProcessImageName first: it reads one string with PROCESS_QUERY_LIMITED_INFORMATION.
    /// MainModule walks the target's module list, which is slow with a game running and throws for
    /// protected (anti-cheat) processes; it is only the fallback.
    /// </summary>
    static string? TryGetPath(Process p)
    {
        if (OperatingSystem.IsWindows() && NativeImagePath(p.Id) is { } path) return path;
        try { return p.MainModule?.FileName; }
        catch { return null; }
    }

    // QueryFullProcessImageName works with PROCESS_QUERY_LIMITED_INFORMATION, which an unelevated
    // caller usually has for its own session's processes even when MainModule throws.
    static string? NativeImagePath(int pid)
    {
        var h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var buf = new char[1024];
            int size = buf.Length;
            return Native.QueryFullProcessImageName(h, 0, buf, ref size) ? new string(buf, 0, size) : null;
        }
        finally { Native.CloseHandle(h); }
    }

    /// <summary>
    /// Everything to capture, whether or not Discord is installed yet: each flavor's root in every
    /// profile (path prefixes match before the folder exists), Squirrel's SquirrelTemp folder where
    /// DiscordSetup.exe unpacks and runs Update.exe, and the installers by file name (they run from
    /// Downloads). Without this a fresh install cannot download Discord on a blocking ISP.
    /// </summary>
    public static IReadOnlyList<string> CaptureTargets()
    {
        var list = new List<string>();
        foreach (var lad in LocalAppDataDirs())
        {
            list.AddRange(Flavors.Select(f => Path.Combine(lad, f) + "\\"));
            list.Add(Path.Combine(lad, "SquirrelTemp") + "\\");
        }
        list.AddRange(Flavors.Select(f => f + "Setup"));   // bare names: DiscordSetup.exe, DiscordPTBSetup.exe, ...
        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Folders scanned for installs (exposed for diagnostics).</summary>
    public static IReadOnlyList<string> ScannedDirs() => LocalAppDataDirs().ToList();

    static IEnumerable<string> LocalAppDataDirs()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var own = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(own) && !own.Contains(@"\systemprofile\", StringComparison.OrdinalIgnoreCase) && seen.Add(own))
            yield return own;

        using var profiles = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList");
        if (profiles is null) yield break;
        foreach (var sid in profiles.GetSubKeyNames())
        {
            if (!sid.StartsWith("S-1-5-21-", StringComparison.Ordinal)) continue; // real user accounts only
            using var k = profiles.OpenSubKey(sid);
            if (k?.GetValue("ProfileImagePath") is not string profile) continue;
            var lad = Path.Combine(Environment.ExpandEnvironmentVariables(profile), "AppData", "Local");
            if (Directory.Exists(lad) && seen.Add(lad))
                yield return lad;
        }
    }

    internal static Version? ParseVersion(string s) => Version.TryParse(s, out var v) ? v : null;
}
