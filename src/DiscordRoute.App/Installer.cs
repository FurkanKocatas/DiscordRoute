using System.Diagnostics;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using DiscordRoute.Core.Engines;
using Microsoft.Win32;

namespace DiscordRoute.App;

/// <summary>
/// Elevated install / uninstall. Everything it creates is listed in docs/ARCHITECTURE.md section 9 and
/// removed by Uninstall. Usage:
///   DiscordRoute.exe install [--cache &lt;dir with verified downloads&gt;]
///   DiscordRoute.exe uninstall [--remove-driver]
/// </summary>
static class Installer
{
    const string FirewallRuleName = "DiscordRoute ProxiFyre";
    const string DriverProductCode = "{4EC4289E-7F4B-424C-8EA9-B7AC9850FFBE}";
    static StreamWriter? _log;

    public static int Install(string[] args)
    {
        if (!IsAdmin()) { Console.Error.WriteLine("install needs administrator rights"); return 5; }
        Directory.CreateDirectory(AppPaths.DataDir);
        using var log = _log = new StreamWriter(AppPaths.InstallLog, append: true) { AutoFlush = true };
        Log($"=== install {DateTime.Now:s} from {AppPaths.CurrentExe}");
        try
        {
            // 1. Stop a running copy (upgrade path): the service, and any tray app running from the
            //    installed exe (it locks the file; the updater reopens it afterwards).
            StopService(AppPaths.ServiceName);
            StopService(AppPaths.ProxiFyreServiceName);
            CloseInstalledUi();

            // 2. Program files.
            Directory.CreateDirectory(AppPaths.InstallDir);
            if (!string.Equals(Path.GetFullPath(AppPaths.CurrentExe), AppPaths.InstalledExe, StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(AppPaths.CurrentExe, AppPaths.InstalledExe, overwrite: true);
                Log("Copied executable to " + AppPaths.InstalledExe);
            }

            // 3. Engines: official binaries, verified against the embedded lock file.
            var lockFile = EngineLock.Parse(ReadResource("engines.lock.json"));
            var cache = Arg(args, "--cache") ?? AppPaths.FindLocalEngineCache();
            var downloads = Path.Combine(AppPaths.EnginesDir, "downloads");
            Directory.CreateDirectory(downloads);
            if (cache is not null && Directory.Exists(cache))
                foreach (var f in Directory.GetFiles(cache))
                    if (!File.Exists(Path.Combine(downloads, Path.GetFileName(f)))) File.Copy(f, Path.Combine(downloads, Path.GetFileName(f)));

            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("DiscordRoute-installer/0.1");
            var fetcher = new EngineFetcher(AppPaths.EnginesDir, http);
            foreach (var name in new[] { "sing-box", "proxifyre" })
            {
                var r = fetcher.FetchAsync(lockFile.Artifacts.Single(a => a.Name == name), pinIfMissing: false, CancellationToken.None).GetAwaiter().GetResult();
                Log($"{name}: sha256 {r.Sha256} pin={(r.PinMatched ? "ok" : "MISMATCH")} {r.Error}");
                if (r.Error is not null) throw new InvalidOperationException($"{name} failed verification: {r.Error}");
            }

            // 4. Windows Packet Filter driver (only if missing).
            if (!DriverInstalled())
            {
                var a = lockFile.Artifacts.Single(x => x.Name == "windows-packet-filter");
                var r = fetcher.FetchAsync(a, false, CancellationToken.None).GetAwaiter().GetResult();
                if (r.Error is not null) throw new InvalidOperationException("driver MSI failed verification: " + r.Error);
                var code = Run("msiexec.exe", $"/i \"{r.File}\" /qn /norestart /l*v \"{Path.Combine(AppPaths.DataDir, "driver-install.log")}\"");
                Log($"driver msiexec exit {code}");
                if (code is not 0 and not 3010) throw new InvalidOperationException($"driver install failed ({code})");
            }
            else Log("Windows Packet Filter driver already installed.");

            // 5. Firewall: ProxiFyre's local redirector receives the redirected flows as inbound
            //    connections. Windows auto-creates BLOCK rules named "proxifyre.exe" when it first
            //    listens without a rule; block wins over allow, so those are removed first.
            Run("netsh.exe", "advfirewall firewall delete rule name=\"proxifyre.exe\"");
            Run("netsh.exe", $"advfirewall firewall delete rule name=\"{FirewallRuleName}\"");
            Run("netsh.exe", $"advfirewall firewall add rule name=\"{FirewallRuleName}\" dir=in action=allow program=\"{AppPaths.ProxiFyreExe}\" enable=yes profile=any");
            Log("Firewall rule added for " + AppPaths.ProxiFyreExe);

            // 6. ProxiFyre as its own (manual start) service; DiscordRoute starts and stops it.
            if (!ServiceExists(AppPaths.ProxiFyreServiceName))
            {
                var code = Run(AppPaths.ProxiFyreExe, "install");
                Log($"ProxiFyre service install exit {code}");
                if (!ServiceExists(AppPaths.ProxiFyreServiceName)) throw new InvalidOperationException("ProxiFyre service was not registered");
            }
            Run("sc.exe", $"config {AppPaths.ProxiFyreServiceName} start= demand");

            // 7. Data folder ACL: SYSTEM and Administrators full, users may read logs; runtime (SOCKS credentials) admin-only.
            SecureDirectory(AppPaths.DataDir, usersRead: true);
            Directory.CreateDirectory(AppPaths.RuntimeDir);
            SecureDirectory(AppPaths.RuntimeDir, usersRead: false);

            // 8. DiscordRoute service: automatic start, restart on failure.
            var bin = $"\\\"{AppPaths.InstalledExe}\\\" --service";
            if (!ServiceExists(AppPaths.ServiceName))
                Run("sc.exe", $"create {AppPaths.ServiceName} binPath= \"{bin}\" start= auto obj= LocalSystem DisplayName= \"DiscordRoute\"");
            else
                Run("sc.exe", $"config {AppPaths.ServiceName} binPath= \"{bin}\" start= auto");
            Run("sc.exe", $"description {AppPaths.ServiceName} \"Routes only Discord around ISP blocking (DPI bypass or WireGuard).\"");
            Run("sc.exe", $"failure {AppPaths.ServiceName} reset= 86400 actions= restart/5000/restart/5000/restart/30000");
            using (var sc = new ServiceController(AppPaths.ServiceName))
            {
                sc.Start();
                sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
            }
            // 9. Start Menu shortcut for all users.
            CreateShortcut(ShortcutPath, AppPaths.InstalledExe);
            Log("Install complete.");
            return 0;
        }
        catch (Exception e)
        {
            Log("INSTALL FAILED: " + e);
            return 1;
        }
    }

    public static int Uninstall(string[] args)
    {
        if (!IsAdmin()) { Console.Error.WriteLine("uninstall needs administrator rights"); return 5; }
        Directory.CreateDirectory(AppPaths.DataDir);
        var tempLog = Path.Combine(Path.GetTempPath(), "DiscordRoute-uninstall.log");
        using var log = _log = new StreamWriter(tempLog, append: true) { AutoFlush = true };
        Log($"=== uninstall {DateTime.Now:s}");

        StopService(AppPaths.ServiceName);               // the service stops the engines on its way down
        if (ServiceExists(AppPaths.ServiceName)) Run("sc.exe", $"delete {AppPaths.ServiceName}");
        StopService(AppPaths.ProxiFyreServiceName);
        if (ServiceExists(AppPaths.ProxiFyreServiceName))
        {
            if (File.Exists(AppPaths.ProxiFyreExe)) Run(AppPaths.ProxiFyreExe, "uninstall");
            if (ServiceExists(AppPaths.ProxiFyreServiceName)) Run("sc.exe", $"delete {AppPaths.ProxiFyreServiceName}");
        }
        Run("netsh.exe", $"advfirewall firewall delete rule name=\"{FirewallRuleName}\"");
        Run("netsh.exe", "advfirewall firewall delete rule name=\"proxifyre.exe\"");
        try { Core.Runtime.DnsPolicy.Remove(); Log("Removed DiscordRoute NRPT rules."); }
        catch (Exception e) { Log("NRPT cleanup: " + e.Message); }

        if (args.Contains("--remove-driver") && DriverInstalled())
            Log($"driver uninstall exit {Run("msiexec.exe", $"/x {DriverProductCode} /qn /norestart")}");

        try { Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true)?.DeleteValue("DiscordRoute", false); } catch { }
        try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\DiscordRoute", false); } catch { }

        try { File.Delete(ShortcutPath); } catch { }
        TryDelete(AppPaths.DataDir);
        // The running exe may be the installed one: delete the folder after we exit.
        if (AppPaths.CurrentExe.StartsWith(AppPaths.InstallDir, StringComparison.OrdinalIgnoreCase))
            Process.Start(new ProcessStartInfo("cmd.exe", $"/c ping -n 3 127.0.0.1 >nul & rmdir /s /q \"{AppPaths.InstallDir}\"") { CreateNoWindow = true, UseShellExecute = false });
        else TryDelete(AppPaths.InstallDir);
        Log("Uninstall complete.");
        return 0;
    }

    static void CloseInstalledUi()
    {
        foreach (var p in Process.GetProcessesByName("DiscordRoute"))
        {
            using (p)
            {
                try
                {
                    if (p.Id == Environment.ProcessId) continue;
                    if (!string.Equals(p.MainModule?.FileName, AppPaths.InstalledExe, StringComparison.OrdinalIgnoreCase)) continue;
                    p.Kill();
                    p.WaitForExit(5000);
                    Log($"Closed running app (pid {p.Id}) to replace its file.");
                }
                catch (Exception e) { Log($"Could not close pid {p.Id}: {e.Message}"); }
            }
        }
    }

    static string ShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "DiscordRoute.lnk");

    /// <summary>Shell link through WScript.Shell (built into Windows), run in a short PowerShell to avoid COM interop code.</summary>
    static void CreateShortcut(string lnk, string target)
    {
        var ps = $"$s=(New-Object -ComObject WScript.Shell).CreateShortcut('{lnk}'); $s.TargetPath='{target}'; " +
                 $"$s.WorkingDirectory='{Path.GetDirectoryName(target)}'; $s.IconLocation='{target},0'; " +
                 "$s.Description='Route Discord around ISP blocking'; $s.Save()";
        Run("powershell.exe", $"-NoProfile -NonInteractive -Command \"{ps}\"");
    }

    public static bool DriverInstalled()
    {
        using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\ndisrd");
        return k is not null;
    }

    static void SecureDirectory(string dir, bool usersRead)
    {
        var di = new DirectoryInfo(dir);
        var sec = new DirectorySecurity();
        sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        if (usersRead)
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
        di.SetAccessControl(sec);
    }

    static void StopService(string name)
    {
        try
        {
            using var sc = new ServiceController(name);
            if (sc.Status is ServiceControllerStatus.Stopped) return;
            if (sc.Status != ServiceControllerStatus.StopPending) sc.Stop();
            sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
            Log($"Stopped {name}");
        }
        catch (InvalidOperationException) { }
        catch (System.ServiceProcess.TimeoutException) { Log($"Timed out stopping {name}"); }
    }

    static bool ServiceExists(string name) =>
        ServiceController.GetServices().Any(s => s.ServiceName.Equals(name, StringComparison.OrdinalIgnoreCase));

    static int Run(string exe, string args)
    {
        var psi = new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        Log($"> {Path.GetFileName(exe)} {args} => {p.ExitCode} {output.Trim().Replace(Environment.NewLine, " | ")}");
        return p.ExitCode;
    }

    static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (Exception e) { Log($"Could not delete {dir}: {e.Message}"); }
    }

    static string ReadResource(string name)
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name) ?? throw new InvalidOperationException("missing resource " + name);
        return new StreamReader(s).ReadToEnd();
    }

    static string? Arg(string[] a, string flag)
    {
        var i = Array.FindIndex(a, x => x.Equals(flag, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
    }

    static bool IsAdmin() => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
    static void Log(string m) => _log?.WriteLine($"{DateTime.Now:HH:mm:ss} {m}");
}
