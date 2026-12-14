using System.Net.Sockets;
using System.Text;
using Microsoft.Win32.SafeHandles;
using System.Text.Json;
using DiscordRoute.Core.Diagnostics;
using DiscordRoute.Core.Runtime;
using DiscordRoute.Core.WireGuard;

namespace DiscordRoute.Mac;

/// <summary>
/// The Unix socket /var/run/discordroute.sock (root:staff, 0660): same protocol as the Windows named
/// pipe, one JSON line each way, {"Cmd":"status|enable|disable|getSettings|setSettings|diag"}.
/// macOS adds "report" (network check) and "version"; their text comes back in Error, like "diag".
/// </summary>
sealed class ControlServer : IAsyncDisposable
{
    readonly Socket _listener;
    readonly MacRouteController _controller;
    readonly CancellationTokenSource _cts = new();
    readonly Task _loop;

    ControlServer(Socket listener, MacRouteController controller)
    {
        _listener = listener;
        _controller = controller;
        _loop = Task.Run(AcceptLoopAsync);
    }

    public static ControlServer Start(MacRouteController controller)
    {
        if (File.Exists(MacPaths.Socket)) File.Delete(MacPaths.Socket);
        var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        s.Bind(new UnixDomainSocketEndPoint(MacPaths.Socket));
        Native.chown(MacPaths.Socket, 0, Native.StaffGroup);
        File.SetUnixFileMode(MacPaths.Socket, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite);
        s.Listen(16);
        Log.Write("Control socket " + MacPaths.Socket);
        return new ControlServer(s, controller);
    }

    async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            Socket client;
            try { client = await _listener.AcceptAsync(_cts.Token); }
            catch (OperationCanceledException) { return; }
            catch (SocketException e) { Log.Write("Accept: " + e.Message); continue; }
            _ = Task.Run(() => HandleAsync(client));
        }
    }

    async Task HandleAsync(Socket client)
    {
        using (client)
        await using (var stream = new NetworkStream(client, ownsSocket: false))
        {
            try
            {
                using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
                await using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                readTimeout.CancelAfter(TimeSpan.FromSeconds(10));
                var line = await reader.ReadLineAsync(readTimeout.Token);
                if (line is null || line.Length > 64 * 1024) return;
                var req = JsonSerializer.Deserialize<PipeRequest>(line);
                if (req is null) return;
                var resp = await AnswerAsync(req, Native.PeerUid(client));
                await writer.WriteLineAsync(JsonSerializer.Serialize(resp));
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or JsonException or SocketException) { }
        }
    }

    async Task<PipeResponse> AnswerAsync(PipeRequest req, uint? peerUid)
    {
        switch (req.Cmd)
        {
            case "status": return new(true, Status: _controller.Status);
            case "enable": _controller.Enable(); Log.Write("Turned on by user."); return new(true, Status: _controller.Status);
            case "disable": await _controller.DisableAsync(); Log.Write("Turned off by user."); return new(true, Status: _controller.Status);
            case "getSettings": return new(true, Settings: _controller.Settings);
            case "diag": return new(true, Error: _controller.Diagnostics());
            case "version": return new(true, Error: Program.Version);
            case "setSettings" when req.Settings is not null:
                var (settings, error) = Validate(req.Settings, peerUid);
                if (error is not null) return new(false, error);
                await _controller.UpdateSettingsAsync(settings!);
                Log.Write($"Settings changed: mode {settings!.Mode}, route voice {settings.RouteVoiceUdp}, DNS fix {settings.DnsFix}, turn on at startup {settings.TurnOnAtStartup}");
                return new(true, Settings: _controller.Settings);
            case "report":
                var st = _controller.Status;
                var text = await NetworkReport.RunAsync(Program.Version, $"{st.State}, {st.Detail}", null, _cts.Token);
                return new(true, Error: text);
            default: return new(false, "unknown command");
        }
    }

    /// <summary>Accepts only known values; a WireGuard profile is imported into the daemon's own folder.</summary>
    static (RouteSettings? Settings, string? Error) Validate(RouteSettings s, uint? peerUid)
    {
        if (s.Mode is not ("auto" or "dpi" or "wireguard")) return (null, "invalid mode");
        if (s.DnsFix is not ("auto" or "on" or "off")) return (null, "invalid DNS fix value");
        if (s.WireGuardConfPath is { Length: > 0 } path && path != MacPaths.WireGuardConf)
        {
            var err = ImportWireGuard(path, peerUid);
            if (err is not null) return (null, err);
            s.WireGuardConfPath = MacPaths.WireGuardConf;
        }
        else if (string.IsNullOrEmpty(s.WireGuardConfPath)) s.WireGuardConfPath = null;
        return (s, null);
    }

    /// <summary>
    /// The menu bar app copies the chosen .conf to /private/tmp/discordroute-wg-*.conf (the daemon has
    /// no access to the user's Documents or Downloads). The file is opened once, without following a
    /// symbolic link and without blocking on a FIFO, and every check is made on that open descriptor:
    /// a regular file with one link, owned by the user on the other end of the socket, at most 64 KB.
    /// Checking the path and then opening it again would let a local user swap in a link to a root-only
    /// file between the two steps; a hard link or another user's file is refused the same way.
    /// </summary>
    static string? ImportWireGuard(string path, uint? peerUid)
    {
        var name = Path.GetFileName(path);
        if (Path.GetDirectoryName(path) is not ("/private/tmp" or "/tmp") || !name.StartsWith("discordroute-wg-", StringComparison.Ordinal) || !name.EndsWith(".conf", StringComparison.Ordinal))
            return "Invalid profile: unexpected location";
        if (peerUid is null) return "Invalid profile: cannot identify the requesting user";

        var fd = Native.open(path, Native.O_RDONLY | Native.O_NOFOLLOW | Native.O_NONBLOCK | Native.O_CLOEXEC);
        if (fd < 0) return "Invalid profile: cannot open it (symbolic links are refused)";
        using var handle = new SafeFileHandle(fd, ownsHandle: true);
        const int MaxSize = 64 * 1024;
        var st = Native.Fstat(fd);
        if (st is not { } s || (s.Mode & Native.S_IFMT) != Native.S_IFREG || s.Links != 1 || s.Uid != peerUid || s.Size > MaxSize)
            return "Invalid profile: not a regular file of yours";
        try
        {
            string text;
            using (var fs = new FileStream(handle, FileAccess.Read, bufferSize: 0))
            {
                var buf = new byte[MaxSize + 1];
                int n = 0, r;
                while (n < buf.Length && (r = fs.Read(buf, n, buf.Length - n)) > 0) n += r;
                if (n > MaxSize) return "Invalid profile: too large";
                text = Encoding.UTF8.GetString(buf, 0, n);
            }
            WireGuardConfig.Parse(text);
            File.WriteAllText(MacPaths.WireGuardConf, text);
            File.SetUnixFileMode(MacPaths.WireGuardConf, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Delete(path);              // unlink does not follow links: at worst it removes the caller's own entry
            Log.Write($"WireGuard profile imported (uid {peerUid}).");
            return null;
        }
        catch (FormatException e) { return "Invalid profile: " + e.Message; }   // the content is the caller's own file
        catch (IOException e) { return "Invalid profile: " + e.Message; }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _listener.Dispose();
        try { await _loop; } catch (OperationCanceledException) { }
        try { File.Delete(MacPaths.Socket); } catch (IOException) { }
        _cts.Dispose();
    }
}
