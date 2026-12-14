using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DiscordRoute.Mac;

static partial class Native
{
    [LibraryImport("libc")] public static partial uint geteuid();
    [LibraryImport("libc", SetLastError = true)] public static partial int kill(int pid, int sig);
    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int chown(string path, uint owner, uint group);

    public const int SIGTERM = 15;
    public const uint StaffGroup = 20;

    public static bool IsRoot => geteuid() == 0;

    /// <summary>Runs a system tool and returns its exit code and combined output (no shell involved).</summary>
    public static (int Code, string Output) Run(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(60000)) { try { p.Kill(); } catch (InvalidOperationException) { } }
        return (p.HasExited ? p.ExitCode : -1, (stdout.Result + stderr.Result).Trim());
    }
}
