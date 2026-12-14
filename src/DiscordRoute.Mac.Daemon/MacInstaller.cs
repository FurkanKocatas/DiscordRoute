using System.Net.Sockets;
using DiscordRoute.Core.Engines;

namespace DiscordRoute.Mac;

/// <summary>
/// install / uninstall, run as root. The menu bar app copies discordrouted into
/// /Library/Application Support/DiscordRoute/bin, checks its SHA256 there and then runs
/// "discordrouted install" from that root-owned copy (never from the user's folders: a root process
/// started from the password dialog cannot read ~/Documents or ~/Downloads, and a user-writable
/// binary run as root would be a privilege escalation).
/// </summary>
static class MacInstaller
{
    public static async Task<int> InstallAsync(CancellationToken ct)
    {
        if (!Native.IsRoot) { Console.Error.WriteLine("install must run as root"); return 1; }
        if (Environment.ProcessPath != MacPaths.DaemonExe)
        {
            Console.Error.WriteLine($"install must run from {MacPaths.DaemonExe}");
            return 1;
        }

        // An older version: stop it first (it removes its resolver files and stops sing-box on SIGTERM).
        Native.Run("/bin/launchctl", "bootout", "system/" + MacPaths.Label);
        SingBoxEngine.KillLeftover();

        foreach (var d in new[] { MacPaths.Base, MacPaths.Bin, MacPaths.Engines, MacPaths.Runtime, MacPaths.Logs })
            Directory.CreateDirectory(d);
        File.SetUnixFileMode(MacPaths.Runtime, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        // Engines: official sing-box, checked against the SHA256 pinned in the embedded lock file.
        var lockFile = Program.EmbeddedLock();
        using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) })
        {
            http.DefaultRequestHeaders.UserAgent.ParseAdd("DiscordRoute-installer/0.2");
            var fetcher = new EngineFetcher(MacPaths.Engines, http);
            foreach (var a in lockFile.For(EngineLock.CurrentPlatform))
            {
                var r = await fetcher.FetchAsync(a, pinIfMissing: false, ct);
                Console.WriteLine($"{a.Name} {a.Version} ({a.Platform}): {(r.Error is null ? "verified" : "FAILED: " + r.Error)}");
                if (r.Error is not null) return 3;
            }
        }
        if (!File.Exists(MacPaths.SingBox)) { Console.Error.WriteLine("sing-box missing after download"); return 3; }

        Native.Run("/usr/sbin/chown", "-R", "root:wheel", MacPaths.Base, MacPaths.Logs);
        Native.Run("/bin/chmod", "-R", "go-w", MacPaths.Base, MacPaths.Logs);

        await File.WriteAllTextAsync(MacPaths.Plist, Plist(), ct);
        Native.Run("/usr/sbin/chown", "root:wheel", MacPaths.Plist);
        File.SetUnixFileMode(MacPaths.Plist, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

        var (code, output) = Native.Run("/bin/launchctl", "bootstrap", "system", MacPaths.Plist);
        if (code != 0) { Console.Error.WriteLine("launchctl bootstrap failed: " + output); return 4; }

        for (int i = 0; i < 60; i++)
        {
            if (await SocketAnswersAsync(ct)) { Console.WriteLine("installed: daemon running"); return 0; }
            await Task.Delay(250, ct);
        }
        Console.Error.WriteLine("daemon did not open its socket; see " + MacPaths.DaemonLog);
        return 5;
    }

    public static int Uninstall()
    {
        if (!Native.IsRoot) { Console.Error.WriteLine("uninstall must run as root"); return 1; }
        // bootout sends SIGTERM: the daemon stops sing-box and removes its resolver files itself.
        Native.Run("/bin/launchctl", "bootout", "system/" + MacPaths.Label);
        SingBoxEngine.KillLeftover();
        try { ResolverFiles.Remove(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Console.Error.WriteLine(e.Message); }
        foreach (var f in new[] { MacPaths.Plist, MacPaths.Socket })
            if (File.Exists(f)) File.Delete(f);
        foreach (var d in new[] { MacPaths.Base, MacPaths.Logs })
            if (Directory.Exists(d)) Directory.Delete(d, recursive: true);
        Console.WriteLine("removed: daemon, engines, settings, logs, resolver files");
        return 0;
    }

    static async Task<bool> SocketAnswersAsync(CancellationToken ct)
    {
        if (!File.Exists(MacPaths.Socket)) return false;
        try
        {
            using var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await s.ConnectAsync(new UnixDomainSocketEndPoint(MacPaths.Socket), ct);
            return true;
        }
        catch (SocketException) { return false; }
    }

    static string Plist() => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
          <key>Label</key><string>{MacPaths.Label}</string>
          <key>ProgramArguments</key>
          <array>
            <string>{MacPaths.DaemonExe}</string>
            <string>daemon</string>
          </array>
          <key>RunAtLoad</key><true/>
          <key>KeepAlive</key><true/>
          <key>ThrottleInterval</key><integer>3</integer>
          <key>StandardOutPath</key><string>{MacPaths.Logs}/launchd.log</string>
          <key>StandardErrorPath</key><string>{MacPaths.Logs}/launchd.log</string>
        </dict>
        </plist>

        """;
}
