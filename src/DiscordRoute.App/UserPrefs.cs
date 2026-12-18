using Microsoft.Win32;

namespace DiscordRoute.App;

/// <summary>Per-user UI preferences (HKCU). Machine-wide routing settings live in the service.</summary>
static class UserPrefs
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string PrefsKey = @"Software\DiscordRoute";

    /// <summary>Open the tray app when the user signs in (points at the installed exe).</summary>
    public static bool LaunchAtSignIn
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue("DiscordRoute") is string;
        }
        set
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value)
            {
                var exe = File.Exists(AppPaths.InstalledExe) ? AppPaths.InstalledExe : AppPaths.CurrentExe;
                k.SetValue("DiscordRoute", $"\"{exe}\" --tray");
            }
            else k.DeleteValue("DiscordRoute", false);
        }
    }

    public static bool CloseToTray
    {
        get => Get("CloseToTray", 1) == 1;
        set => Set("CloseToTray", value ? 1 : 0);
    }

    /// <summary>"en" or "tr"; null until the user picks one (then the Windows display language decides).</summary>
    public static string? Language
    {
        get { using var k = Registry.CurrentUser.OpenSubKey(PrefsKey); return k?.GetValue("Language") as string; }
        set { using var k = Registry.CurrentUser.CreateSubKey(PrefsKey); k.SetValue("Language", value ?? "en", RegistryValueKind.String); }
    }

    public static bool FirstRunDone
    {
        get => Get("FirstRunDone", 0) == 1;
        set => Set("FirstRunDone", value ? 1 : 0);
    }

    /// <summary>Look for a new release on GitHub every 6 hours (on by default). Nothing installs without a click.</summary>
    public static bool CheckForUpdates
    {
        get => Get("CheckForUpdates", 1) == 1;
        set => Set("CheckForUpdates", value ? 1 : 0);
    }

    /// <summary>When the last automatic or manual check succeeded (UTC).</summary>
    public static DateTime LastUpdateCheck
    {
        get => DateTime.TryParse(GetString("LastUpdateCheck"), null, System.Globalization.DateTimeStyles.RoundtripKind, out var t) ? t : DateTime.MinValue;
        set => SetString("LastUpdateCheck", value.ToUniversalTime().ToString("O"));
    }

    /// <summary>Tag of the latest release seen by the last check (v1.2.3), so the banner survives a restart.</summary>
    public static string? LatestSeen { get => GetString("LatestSeen"); set => SetString("LatestSeen", value); }

    /// <summary>Version the tray notification was last shown for (one notification per version).</summary>
    public static string? NotifiedVersion { get => GetString("NotifiedVersion"); set => SetString("NotifiedVersion", value); }

    static string? GetString(string name)
    {
        using var k = Registry.CurrentUser.OpenSubKey(PrefsKey);
        return k?.GetValue(name) as string;
    }

    static void SetString(string name, string? v)
    {
        using var k = Registry.CurrentUser.CreateSubKey(PrefsKey);
        if (v is null) k.DeleteValue(name, false);
        else k.SetValue(name, v, RegistryValueKind.String);
    }

    static int Get(string name, int dflt)
    {
        using var k = Registry.CurrentUser.OpenSubKey(PrefsKey);
        return k?.GetValue(name) is int i ? i : dflt;
    }

    static void Set(string name, int v)
    {
        using var k = Registry.CurrentUser.CreateSubKey(PrefsKey);
        k.SetValue(name, v, RegistryValueKind.DWord);
    }
}
