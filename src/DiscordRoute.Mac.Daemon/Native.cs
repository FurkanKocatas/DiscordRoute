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

    // open(2) is variadic; called with two arguments only (no mode), which is safe on arm64 and x64.
    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int open(string path, int flags);
    public const int O_RDONLY = 0x0000, O_NONBLOCK = 0x0004, O_NOFOLLOW = 0x0100, O_CLOEXEC = 0x01000000;

    // 64-bit inode struct stat: "fstat" on arm64, "fstat$INODE64" on x86_64 (plain "fstat" is the old layout there).
    [LibraryImport("libc", EntryPoint = "fstat", SetLastError = true)] private static partial int FstatArm64(int fd, byte[] buf);
    [LibraryImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)] private static partial int FstatX64(int fd, byte[] buf);

    public const int S_IFMT = 0xF000, S_IFREG = 0x8000;
    public readonly record struct FileStat(int Mode, int Links, uint Uid, long Size);

    /// <summary>fstat on an open descriptor: st_mode @4, st_nlink @6, st_uid @16, st_size @96 (struct stat, 64-bit inode).</summary>
    public static FileStat? Fstat(int fd)
    {
        var buf = new byte[256];
        var rc = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? FstatArm64(fd, buf) : FstatX64(fd, buf);
        if (rc != 0) return null;
        return new FileStat(BitConverter.ToUInt16(buf, 4), BitConverter.ToUInt16(buf, 6), BitConverter.ToUInt32(buf, 16), BitConverter.ToInt64(buf, 96));
    }

    /// <summary>uid of the process on the other end of a Unix socket (LOCAL_PEERCRED, struct xucred: version @0, uid @4).</summary>
    public static uint? PeerUid(System.Net.Sockets.Socket s)
    {
        try
        {
            Span<byte> cred = stackalloc byte[76];
            var n = s.GetRawSocketOption(0 /* SOL_LOCAL */, 1 /* LOCAL_PEERCRED */, cred);
            return n >= 8 && BitConverter.ToUInt32(cred[..4]) == 0 /* XUCRED_VERSION */ ? BitConverter.ToUInt32(cred[4..8]) : null;
        }
        catch (System.Net.Sockets.SocketException) { return null; }
    }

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
