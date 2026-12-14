namespace DiscordRoute.App;

static class AppPaths
{
    public const string ServiceName = "DiscordRoute";
    public const string PipeName = "DiscordRoute";
    public const string ProxiFyreServiceName = "ProxiFyreService";

    public static string InstallDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "DiscordRoute");
    public static string InstalledExe => Path.Combine(InstallDir, "DiscordRoute.exe");
    public static string EnginesDir => Path.Combine(InstallDir, "engines");
    public static string EngineBinDir => Path.Combine(EnginesDir, "bin");
    public static string ProxiFyreExe => Path.Combine(EngineBinDir, "proxifyre", "ProxiFyre.exe");

    public static string DataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "DiscordRoute");
    public static string RuntimeDir => Path.Combine(DataDir, "runtime");
    public static string SettingsFile => Path.Combine(DataDir, "settings.json");
    public static string ServiceLog => Path.Combine(DataDir, "service.log");
    public static string InstallLog => Path.Combine(DataDir, "install.log");

    public static string CurrentExe => Environment.ProcessPath ?? InstalledExe;

    /// <summary>Dev convenience: an engines folder with already verified downloads above the running exe.</summary>
    public static string? FindLocalEngineCache()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            var dl = Path.Combine(d.FullName, "engines", "downloads");
            if (Directory.Exists(dl)) return dl;
        }
        return null;
    }
}
