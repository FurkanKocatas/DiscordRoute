namespace DiscordRoute.Mac;

/// <summary>Where the macOS daemon keeps its files. Everything is root-owned and outside the user's home.</summary>
static class MacPaths
{
    /// <summary>launchd label; also the prefix of the menu bar app's bundle identifier.</summary>
    public const string Label = "io.github.furkankocatas.discordroute";

    public const string Base = "/Library/Application Support/DiscordRoute";
    public static readonly string Bin = Path.Combine(Base, "bin");
    public static readonly string DaemonExe = Path.Combine(Bin, "discordrouted");
    public static readonly string Engines = Path.Combine(Base, "engines");
    public static readonly string SingBox = Path.Combine(Engines, "bin", "sing-box", "sing-box");
    public static readonly string Runtime = Path.Combine(Base, "runtime");
    public static readonly string Settings = Path.Combine(Base, "settings.json");
    /// <summary>Imported WireGuard profile (root only): the daemon cannot read files in the user's Documents.</summary>
    public static readonly string WireGuardConf = Path.Combine(Base, "wireguard.conf");
    /// <summary>Marker: /etc/resolver did not exist before DiscordRoute created it, so it may be removed again.</summary>
    public static readonly string ResolverDirCreated = Path.Combine(Base, "resolver-dir-created");

    public const string Logs = "/Library/Logs/DiscordRoute";
    public static readonly string DaemonLog = Path.Combine(Logs, "daemon.log");

    public const string Socket = "/var/run/discordroute.sock";
    public static readonly string Plist = $"/Library/LaunchDaemons/{Label}.plist";

    /// <summary>Port of sing-box's DNS inbound for the resolver files (53 may be taken by other tools).</summary>
    public const int DnsPort = 5354;
}
