using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DiscordRoute.Core;
using DiscordRoute.Core.Diagnostics;
using DiscordRoute.Core.Engines;
using DiscordRoute.Core.Runtime;

[assembly: SupportedOSPlatform("macos")]

namespace DiscordRoute.Mac;

/// <summary>
/// discordrouted: the macOS background part.
///   daemon                                  run as the launchd job (root): routing, health, control socket
///   install | uninstall                     set up or remove the launchd job, engines and files (root)
///   ctl CMD                                 send one command to the running daemon and print the answer
///   routes                                  print the destination ranges that would enter the TUN
///   config --out FILE [--log FILE] [--doh IP]  write a DPI-mode sing-box config with the Discord-only TUN
///   fetch --engines DIR                     download and verify this Mac's engines (embedded lock file)
/// </summary>
static class Program
{
    public static string Version =>
        typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    static async Task<int> Main(string[] args)
    {
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        try
        {
            return args.FirstOrDefault() switch
            {
                "daemon" => await DaemonAsync(),
                "install" => await MacInstaller.InstallAsync(cts.Token),
                "uninstall" => MacInstaller.Uninstall(),
                "ctl" => await CtlAsync(args),
                "version" => Print(Version),
                "routes" => await RoutesAsync(args, cts.Token),
                "config" => await ConfigAsync(args, cts.Token),
                "fetch" => await FetchAsync(args, cts.Token),
                _ => Usage(),
            };
        }
        catch (OperationCanceledException) { return 130; }
        catch (Exception e) { Console.Error.WriteLine("error: " + e.GetBaseException().Message); return 1; }
    }

    static int Usage()
    {
        Console.Error.WriteLine("""
            usage: discordrouted daemon | install | uninstall | version
                   discordrouted ctl status|enable|disable|getSettings|diag|report
                   discordrouted routes [--doh IP]
                   discordrouted config --out FILE [--log FILE] [--doh IP]
                   discordrouted fetch --engines DIR
            """);
        return 2;
    }

    static int Print(string s) { Console.WriteLine(s); return 0; }

    public static EngineLock EmbeddedLock()
    {
        using var res = typeof(Program).Assembly.GetManifestResourceStream("engines.lock.json")
            ?? throw new InvalidOperationException("embedded engines.lock.json missing");
        return EngineLock.Parse(new StreamReader(res).ReadToEnd());
    }

    /// <summary>The launchd job: runs until SIGTERM (launchctl bootout, shutdown), then stops routing cleanly.</summary>
    static async Task<int> DaemonAsync()
    {
        if (!Native.IsRoot) { Console.Error.WriteLine("the daemon must run as root (launchd)"); return 1; }
        Directory.CreateDirectory(MacPaths.Logs);
        Directory.CreateDirectory(MacPaths.Runtime);
        Log.File = MacPaths.DaemonLog;
        Log.Write($"DiscordRoute daemon {Version} starting (pid {Environment.ProcessId}, {RuntimeInformation.OSDescription}, {RuntimeInformation.OSArchitecture})");
        DirectSockets.Configure = MacNet.BindToDefault;

        using var stop = new CancellationTokenSource();
        using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; stop.Cancel(); });
        using var intr = PosixSignalRegistration.Create(PosixSignal.SIGINT, c => { c.Cancel = true; stop.Cancel(); });
        await using (var controller = new MacRouteController())
        {
            controller.OnStart();
            await using var server = ControlServer.Start(controller);
            try { await Task.Delay(Timeout.Infinite, stop.Token); } catch (OperationCanceledException) { }
            Log.Write("Stopping on signal.");
        }
        Log.Write("Stopped: engine and resolver files removed.");
        return 0;
    }

    /// <summary>
    /// Test helper: one request over the control socket, answer printed as JSON.
    /// "ctl set Name=value ..." changes settings (DnsFix=on, Mode=dpi, RouteVoiceUdp=true, ...).
    /// </summary>
    static async Task<int> CtlAsync(string[] args)
    {
        var cmd = args.Length > 1 ? args[1] : "status";
        PipeRequest request;
        if (cmd == "set")
        {
            var current = (await SendAsync(new PipeRequest("getSettings")))?.Settings;
            if (current is null) { Console.Error.WriteLine("the daemon is not running"); return 1; }
            var node = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(current))!.AsObject();
            foreach (var pair in args.Skip(2))
            {
                var (key, value) = (pair.Split('=', 2)[0], pair.Split('=', 2).ElementAtOrDefault(1) ?? "");
                if (!node.ContainsKey(key)) { Console.Error.WriteLine("unknown setting " + key); return 2; }
                node[key] = bool.TryParse(value, out var b) ? b : value;
            }
            request = new PipeRequest("setSettings", node.Deserialize<RouteSettings>());
        }
        else request = new PipeRequest(cmd);

        var answer = await SendAsync(request);
        if (answer is null) { Console.Error.WriteLine("the daemon is not running (no answer on " + MacPaths.Socket + ")"); return 1; }
        Console.WriteLine(JsonSerializer.Serialize(answer, new JsonSerializerOptions { WriteIndented = true }));
        return answer.Ok ? 0 : 1;
    }

    static async Task<PipeResponse?> SendAsync(PipeRequest request)
    {
        try
        {
            using var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await s.ConnectAsync(new UnixDomainSocketEndPoint(MacPaths.Socket));
            await using var stream = new NetworkStream(s);
            await using var w = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var r = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            await w.WriteLineAsync(JsonSerializer.Serialize(request));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            var line = await r.ReadLineAsync(timeout.Token);
            return line is null ? null : JsonSerializer.Deserialize<PipeResponse>(line);
        }
        catch (Exception e) when (e is SocketException or IOException or OperationCanceledException or JsonException) { return null; }
    }

    static string? Arg(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    static async Task<string> DohAsync(string[] args, CancellationToken ct) =>
        Arg(args, "--doh") ?? await BlockingProbe.PickDohServerAsync(ct) ?? "1.1.1.1";

    static async Task<IReadOnlyList<string>> RoutesFor(string doh, CancellationToken ct) =>
        await DiscordRoutes.BuildAsync((h, c) => BlockingProbe.ResolveDohAsync(h, c, doh), ct);

    static async Task<int> RoutesAsync(string[] args, CancellationToken ct)
    {
        var doh = await DohAsync(args, ct);
        Console.WriteLine($"# DoH server {doh}");
        foreach (var r in await RoutesFor(doh, ct)) Console.WriteLine(r);
        return 0;
    }

    static async Task<int> ConfigAsync(string[] args, CancellationToken ct)
    {
        var output = Arg(args, "--out");
        if (output is null) return Usage();
        output = Path.GetFullPath(output);
        var dir = Path.GetDirectoryName(output)!;
        Directory.CreateDirectory(dir);
        var log = Path.GetFullPath(Arg(args, "--log") ?? Path.Combine(dir, "sing-box.log"));

        var doh = await DohAsync(args, ct);
        var routes = await RoutesFor(doh, ct);
        int socksPort = FreePort(), clashPort = FreePort();
        string user = "dr-" + Token(6), pass = Token(24), secret = Token(24);

        await File.WriteAllTextAsync(output, SingBoxConfig.Build(new SingBoxConfig.Options(
            RouteMode.Dpi, socksPort, user, pass, clashPort, secret, log,
            DohServer: doh, Tun: new SingBoxConfig.TunOptions(routes))), ct);
        // Credentials for tools that test through the SOCKS inbound (health checks).
        var session = Path.Combine(dir, "session.json");
        await File.WriteAllTextAsync(session, JsonSerializer.Serialize(
            new { SocksPort = socksPort, SocksUser = user, SocksPassword = pass, ClashPort = clashPort, ClashSecret = secret, Routes = routes },
            new JsonSerializerOptions { WriteIndented = true }), ct);
        File.SetUnixFileMode(output, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.SetUnixFileMode(session, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        Console.WriteLine($"config  {output}");
        Console.WriteLine($"session {session}");
        Console.WriteLine($"DoH {doh}; TUN routes: {string.Join(", ", routes)}");
        return 0;
    }

    static async Task<int> FetchAsync(string[] args, CancellationToken ct)
    {
        var engines = Arg(args, "--engines");
        if (engines is null) return Usage();
        var lockFile = EmbeddedLock();
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("DiscordRoute-fetch/0.1");
        var fetcher = new EngineFetcher(Path.GetFullPath(engines), http);
        int failures = 0;
        foreach (var a in lockFile.For(EngineLock.CurrentPlatform))
        {
            var r = await fetcher.FetchAsync(a, pinIfMissing: false, ct);
            Console.WriteLine($"{(r.Error is null ? "ok  " : "FAIL")} {a.Name} {a.Version} ({a.Platform}) sha256 {r.Sha256}{(r.Error is null ? "" : "  " + r.Error)}");
            if (r.Error is not null) failures++;
        }
        return failures == 0 ? 0 : 3;
    }

    static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    static string Token(int bytes) => Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();
}
