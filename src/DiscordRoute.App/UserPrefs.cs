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
