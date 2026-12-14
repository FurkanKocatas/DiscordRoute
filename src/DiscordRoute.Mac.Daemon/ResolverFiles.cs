using DiscordRoute.Core.Engines;

namespace DiscordRoute.Mac;

/// <summary>
/// Discord-only DNS on macOS (man 5 resolver): one file per Discord domain in /etc/resolver sends
/// that domain and its subdomains to sing-box's DNS inbound on 127.0.0.1, which resolves over DoH.
/// Every other name keeps the system resolver. Files carry a marker line, are never written over a
/// file DiscordRoute did not create, and are removed on stop, at daemon start and on uninstall.
/// </summary>
static class ResolverFiles
{
    const string Dir = "/etc/resolver";
    const string Marker = "# DiscordRoute";

    public static int Apply(int port)
    {
        if (!Directory.Exists(Dir))
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(MacPaths.ResolverDirCreated, "");
        }
        int written = 0;
        foreach (var domain in SingBoxConfig.DiscordDomains)
        {
            var path = Path.Combine(Dir, domain);
            if (File.Exists(path) && !IsOurs(path)) { Log.Write($"DNS fix: {path} exists and is not DiscordRoute's, left alone"); continue; }
            File.WriteAllText(path, $"{Marker}: Discord names go to the local DNS-over-HTTPS resolver while routing is on\nnameserver 127.0.0.1\nport {port}\n");
            written++;
        }
        Flush();
        return written;
    }

    public static int Remove()
    {
        if (!Directory.Exists(Dir)) return 0;
        int removed = 0;
        foreach (var path in Directory.GetFiles(Dir))
        {
            if (!IsOurs(path)) continue;
            File.Delete(path);
            removed++;
        }
        if (File.Exists(MacPaths.ResolverDirCreated) && Directory.GetFileSystemEntries(Dir).Length == 0)
        {
            Directory.Delete(Dir);
            File.Delete(MacPaths.ResolverDirCreated);
        }
        if (removed > 0) Flush();
        return removed;
    }

    public static bool AnyApplied() => Directory.Exists(Dir) && Directory.GetFiles(Dir).Any(IsOurs);

    static bool IsOurs(string path)
    {
        try { using var r = new StreamReader(path); return r.ReadLine()?.StartsWith(Marker, StringComparison.Ordinal) == true; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    static void Flush()
    {
        Native.Run("/usr/bin/dscacheutil", "-flushcache");
        Native.Run("/usr/bin/killall", "-HUP", "mDNSResponder");
    }
}
