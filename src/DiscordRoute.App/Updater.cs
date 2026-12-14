using System.ComponentModel;
using System.Diagnostics;

namespace DiscordRoute.App;

/// <summary>
/// Keeps exactly one installed copy. When a downloaded DiscordRoute.exe is started while the
/// service is installed:
///   newer than the installed copy  -> run its installer elevated (upgrade), then open the installed copy
///   same or older                  -> just open the installed copy
/// Declining the UAC prompt keeps the old version and opens it; nothing is half-replaced because
/// the installer stops the services before copying.
/// </summary>
static class Updater
{
    /// <returns>true when this process should exit because the installed copy was started instead.</returns>
    public static bool HandOffOrUpgrade(string[] args)
    {
        var current = AppPaths.CurrentExe;
        var installed = AppPaths.InstalledExe;
        if (!File.Exists(installed) || string.Equals(Path.GetFullPath(current), installed, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!PipeClient.ServiceInstalled()) return false;

        var mine = Version(current);
        var theirs = Version(installed);
        if (mine > theirs)
        {
            try
            {
                var psi = new ProcessStartInfo(current, "install") { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
                using var p = Process.Start(psi)!;
                p.WaitForExit();
            }
            catch (Win32Exception) { /* UAC declined: keep the installed version */ }
        }
        try
        {
            Process.Start(new ProcessStartInfo(installed, args.Contains("--tray") ? "--tray" : "") { UseShellExecute = true });
            return true;
        }
        catch (Win32Exception) { return false; }
    }

    static Version Version(string exe)
    {
        var v = FileVersionInfo.GetVersionInfo(exe);
        return new Version(v.FileMajorPart, v.FileMinorPart, v.FileBuildPart);
    }
}
