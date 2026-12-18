using System.Diagnostics;
using System.Net;
using System.Security.Principal;
using System.Text.Json;
using DiscordRoute.Core.Diagnostics;
using DiscordRoute.Core.Discord;
using DiscordRoute.Core.Engines;
using DiscordRoute.Core.Health;
using DiscordRoute.Core.Runtime;
using DiscordRoute.Core.Updates;

namespace DiscordRoute.Cli;

static class Commands
{
    const string Usage = """
        discordroute <command> [options]

          detect                    List Discord installs and running Discord processes
          probe                     Classify ISP blocking (DNS / SNI DPI / IP) for Discord hosts
          fetch [--with-wgcf]       Download pinned engine binaries, verify SHA256 (+ Authenticode where signed)
          run [options]             Start the engines and print live health (Ctrl+C stops and cleans up)
              --mode dpi|wireguard    dpi (default): direct + TLS record split for Discord domains
                                      wireguard: everything Discord sends goes through --wg <file.conf>
              --wg <file.conf>        WireGuard / WARP profile (wg-quick format)
              --tcp-only              capture only TCP (Discord voice UDP stays on the normal path)
              --fragment-all          dpi: split every captured TLS hello, not only Discord domains
              --engine-only           start sing-box only (no driver, no admin): engine self-test
              --with-probe            also capture the verify probe (needed for 'verify')
              --duration <seconds>    stop by itself after this long (automation)
          verify                    While 'run --with-probe' is active: prove what is tunneled and what is not
          bench [--udp|--tcp] [--target ip:port] [--count n] [--out file.json]
                                    UDP round trips from this (non-captured) process, for the overhead test
          report                    Shareable network check (same as the app's Diagnostics)
          update-check [--as-version x.y.z] [--feed <releases url>] [--download <dir>] [--asset name]
                                    The app's update check: latest release, and optionally its verified download
          network                   Print the network fingerprint the service compares on network changes
          desync [host ...]         Try DiscordRoute's own ClientHello desync strategies against Discord hosts, directly
          plan [--only kind] [--wg file.conf]
                                    The service's per-name method choice (trial engine + relay, no driver), then the
                                    engine with those routes; --only fragment|desync|spoof|tunnel limits the ladder
          help                      Show this text
        """;

    public static async Task<int> RunAsync(string[] args)
    {
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        var cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "help";
        var opts = new Opts(args.Skip(1).ToArray());
        try
        {
            return cmd switch
            {
                "detect" => Detect(),
                "probe" => await ProbeAsync(cts.Token),
                "fetch" => await FetchAsync(opts, cts.Token),
                "run" => await RunEnginesAsync(opts, cts.Token),
                "verify" => await VerifyAsync(cts.Token),
                "bench" => await BenchAsync(opts, cts.Token),
                "report" => await ReportAsync(cts.Token),
                "update-check" => await UpdateCheckAsync(opts, cts.Token),
                "network" => Network(),
                "desync" => await DesyncAsync(args.Skip(1).Where(a => !a.StartsWith('-')).ToArray(), cts.Token),
                "plan" => await PlanAsync(opts, cts.Token),
                _ => Help(),
            };
        }
        catch (OperationCanceledException) { return 130; }
        catch (Exception e) when (e is InvalidOperationException or InvalidDataException or FileNotFoundException or ArgumentException or TimeoutException
                                  or UpdateException or HttpRequestException)
        {
            Console.Error.WriteLine("error: " + e.Message);
            return 1;
        }
    }

    static int Help() { Console.WriteLine(Usage); return 0; }

    // ---------- update-check / network ----------
    static async Task<int> UpdateCheckAsync(Opts o, CancellationToken ct)
    {
        var current = o.Value("--as-version") is { } v ? UpdateChecker.Normalize(Version.Parse(v))
            : UpdateChecker.Normalize(typeof(Commands).Assembly.GetName().Version ?? new Version(0, 0, 0));
        using var checker = new UpdateChecker($"DiscordRoute-cli/{current.ToString(3)}", o.Value("--feed") ?? UpdateChecker.DefaultReleases);
        var latest = await checker.LatestAsync(ct);
        Console.WriteLine($"current {current.ToString(3)}, latest {latest.Tag} ({latest.Page})");
        Console.WriteLine(latest.Version > current ? "update available" : "up to date");
        if (o.Value("--download") is not { } dir) return 0;

        var asset = o.Value("--asset") ?? "DiscordRoute.exe";
        var file = Path.Combine(dir, asset);
        var sw = Stopwatch.StartNew();
        var hash = await checker.DownloadAsync(latest, asset, file, null, ct);
        Console.WriteLine($"downloaded {asset}: {new FileInfo(file).Length} bytes in {sw.Elapsed.TotalSeconds:F1} s, sha256 {hash} matches {UpdateChecker.SumsFile}");
        if (asset.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            var fv = FileVersionInfo.GetVersionInfo(file);
            var fileVersion = new Version(fv.FileMajorPart, fv.FileMinorPart, fv.FileBuildPart);
            Console.WriteLine($"file version {fileVersion}: {(fileVersion == latest.Version ? "matches the tag" : "DOES NOT match the tag")}");
            var sig = Authenticode.Verify(file);
            Console.WriteLine($"signature: {(sig.Valid ? sig.Subject : "none (unsigned release)")}");
        }
        return 0;
    }

    static int Network()
    {
        var fp = NetworkFingerprint.Compute();
        Console.WriteLine(fp.Length > 0 ? fp.Replace("; ", Environment.NewLine) : "(offline: no interface with a default gateway)");
        return 0;
    }

    // ---------- paths ----------
    static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "engines", "engines.lock.json"))) return d.FullName;
        throw new InvalidOperationException("engines/engines.lock.json not found above " + AppContext.BaseDirectory);
    }
    static string EnginesDir => Path.Combine(RepoRoot(), "engines");
    static string RuntimeDir => Path.Combine(RepoRoot(), "runtime");
    static string ProbeSource => Path.Combine(RepoRoot(), "artifacts", "probe", "drprobe.exe");
    static string ProbeInDir => Path.Combine(RuntimeDir, "probe-in");
    static string ProbeOutDir => Path.Combine(RuntimeDir, "probe-out");

    // ---------- detect / probe ----------
    static int Detect()
    {
        var installs = DiscordLocator.FindInstalls();
        if (installs.Count == 0) Console.WriteLine("No Discord installation found.");
        foreach (var i in installs)
            Console.WriteLine($"{i.Flavor,-18} {(i.Uninstalled ? "UNINSTALLED" : i.CurrentVersion),-12} {i.Root}");
        var procs = DiscordLocator.FindProcesses(installs);
        Console.WriteLine($"\nRunning Discord processes: {procs.Count}");
        foreach (var p in procs) Console.WriteLine($"  pid {p.Pid,-6} {p.Name,-16} {p.Path ?? "(path not readable)"}");
        return 0;
    }

    static async Task<int> ProbeAsync(CancellationToken ct)
    {
        Console.WriteLine("DNS: system resolver vs DoH (1.1.1.1)");
        var ips = new Dictionary<string, IPAddress>();
        foreach (var h in BlockingProbe.DefaultHosts)
        {
            var r = await BlockingProbe.CheckDnsAsync(h, ct);
            var verdict = r.Error is not null ? $"ERROR {r.Error}" : r.Agrees ? "ok" : "MISMATCH (possible DNS poisoning)";
            Console.WriteLine($"  {h,-24} {verdict}");
            var pick = r.DoH.FirstOrDefault() ?? r.System.FirstOrDefault();
            if (pick is not null) ips[h] = IPAddress.Parse(pick);
        }

        Console.WriteLine("\nTLS to the real IP: plain / TCP split / TLS record split at SNI");
        int blocked = 0, fixedByRecord = 0;
        foreach (var (h, ip) in ips)
        {
            var results = new List<TlsResult>();
            foreach (var mode in Enum.GetValues<TlsMode>()) results.Add(await BlockingProbe.CheckTlsAsync(h, ip, mode, ct));
            Console.WriteLine($"  {h,-24} " + string.Join("  ", results.Select(r => $"{r.Mode}={(r.Ok ? "OK" : "FAIL")}")));
            if (!results[0].Ok) { blocked++; Console.WriteLine($"      plain: {results[0].Detail}"); }
            if (!results[0].Ok && results[2].Ok) fixedByRecord++;
        }
        if (ips.TryGetValue("discord.com", out var dip))
        {
            var ctl = await BlockingProbe.CheckTlsAsync("example.com", dip, TlsMode.Plain, ct);
            Console.WriteLine($"\nControl: discord.com IP with SNI example.com -> {(ctl.Ok ? "reachable (no IP block)" : "FAIL " + ctl.Detail)}");
        }
        Console.WriteLine($"\nSummary: {blocked} host(s) reset on plain TLS; TLS record split fixes {fixedByRecord} of them.");
        if (Process.GetCurrentProcess().ProcessName.Contains("discord", StringComparison.OrdinalIgnoreCase))
            Console.WriteLine("Note: a name-based split tunnel (e.g. WireSock with AllowedApps=discord) would also capture this tool and hide the ISP's behaviour.");
        return 0;
    }

    // ---------- fetch ----------
    static async Task<int> FetchAsync(Opts o, CancellationToken ct)
    {
        var lockPath = Path.Combine(EnginesDir, "engines.lock.json");
        var lockFile = EngineLock.Load(lockPath);
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("DiscordRoute-fetch/0.1");
        var fetcher = new EngineFetcher(EnginesDir, http);
        int failures = 0;
        foreach (var a in lockFile.For(EngineLock.CurrentPlatform))
        {
            if (a.Name == "wgcf" && !o.Has("--with-wgcf")) { Console.WriteLine($"skip  {a.Name} (optional, use --with-wgcf)"); continue; }
            var r = await fetcher.FetchAsync(a, pinIfMissing: o.Has("--pin"), ct);
            var sig = r.Signature is null ? "unsigned upstream" : r.Signature.Valid ? $"signed: {r.Signature.Subject}" : $"SIGNATURE INVALID 0x{r.Signature.Status:X8}";
            var side = r.SidecarMatched switch { true => "publisher checksum ok", false => "PUBLISHER CHECKSUM MISMATCH", null => "no publisher checksum" };
            Console.WriteLine($"{(r.Error is null ? "ok   " : "FAIL ")} {a.Name} {a.Version}  sha256 {r.Sha256[..Math.Min(16, r.Sha256.Length)]}...  pin {(r.PinMatched ? "ok" : "MISMATCH")}, {side}, {sig}");
            if (r.Error is not null) { Console.WriteLine($"      {r.Error}"); failures++; }
            Console.WriteLine($"      license: {a.License}");
        }
        if (o.Has("--pin")) lockFile.Save(lockPath);
        return failures == 0 ? 0 : 2;
    }

    // ---------- run ----------
    static async Task<int> RunEnginesAsync(Opts o, CancellationToken outer)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(outer);
        var ct = cts.Token;
        var mode = o.Value("--mode")?.ToLowerInvariant() switch
        {
            null or "dpi" => RouteMode.Dpi,
            "wireguard" or "wg" or "warp" => RouteMode.WireGuard,
            var m => throw new ArgumentException($"unknown mode '{m}'"),
        };
        var engineOnly = o.Has("--engine-only");
        var unelevated = !engineOnly && !IsAdmin();
        if (unelevated)
            Console.WriteLine("Not elevated: ProxiFyre runs in its limited --allow-not-admin mode (captures processes of this user only).");

        var extra = new List<string>();
        if (o.Has("--with-probe"))
        {
            if (!File.Exists(ProbeSource)) throw new FileNotFoundException("publish the probe first: dotnet publish src/DiscordRoute.Probe -c Release -o artifacts/probe", ProbeSource);
            Directory.CreateDirectory(ProbeInDir); Directory.CreateDirectory(ProbeOutDir);
            File.Copy(ProbeSource, Path.Combine(ProbeInDir, "drprobe-in.exe"), true);
            File.Copy(ProbeSource, Path.Combine(ProbeOutDir, "drprobe-out.exe"), true);
            extra.Add(ProbeInDir + "\\");
        }

        await using var orch = new Orchestrator(new RunOptions(
            mode, Path.Combine(EnginesDir, "bin"), RuntimeDir, o.Value("--wg"),
            CaptureUdp: !o.Has("--tcp-only"), FragmentAllTls: o.Has("--fragment-all"),
            ExtraCapturePaths: extra, StartProxiFyre: !engineOnly, Unelevated: unelevated), Console.WriteLine);
        await orch.StartAsync(ct);
        foreach (var c in await orch.CheckStartupHostsAsync(ct))
            Console.WriteLine($"Startup check: {c.Host} {(c.Ok ? $"OK ({c.Ms:F0} ms)" : $"FAIL ({c.Error})")}");
        if (int.TryParse(o.Value("--duration"), out var secs)) cts.CancelAfter(TimeSpan.FromSeconds(secs));
        Console.WriteLine("Running. Ctrl+C stops. Columns: TCP=HTTPS to discord.com via engine, UDP=DNS via SOCKS5 UDP, engines CPU/RAM\n");
        try
        {
            await orch.MonitorAsync(s => Console.WriteLine(
                $"{s.At:HH:mm:ss}  ping {(s.PingMs?.ToString("F0") ?? "-"),4} ms  HTTPS {(s.TcpOk ? $"{s.TcpMs,6:F0} ms" : "FAIL     ")}  UDP loss {s.UdpLossPercent,3:F0}% avg {(s.UdpAvgMs?.ToString("F0") ?? "-"),4} ms  " +
                $"conns {s.Connections,3}  up {Kb(s.UpBytes)} down {Kb(s.DownBytes)}  cpu {s.EngineCpu,5:F2}%  ram {s.EngineMemMb,5:F1} MB" +
                (s.TcpError is null ? "" : $"  ({s.TcpError})")), ct);
        }
        catch (OperationCanceledException) { }
        return 0;
    }

    // ---------- verify ----------
    static async Task<int> VerifyAsync(CancellationToken ct)
    {
        var statePath = Path.Combine(RuntimeDir, "state.json");
        if (!File.Exists(statePath)) throw new InvalidOperationException("no running session: start 'discordroute run --with-probe' in an elevated terminal first");
        var st = JsonSerializer.Deserialize<SessionState>(await File.ReadAllTextAsync(statePath, ct))!;
        Console.WriteLine($"Session: mode {st.Mode}, UDP capture {(st.CaptureUdp ? "on" : "off")}, started {st.StartedAt:HH:mm:ss}");

        var inside = await RunProbe(Path.Combine(ProbeInDir, "drprobe-in.exe"), ct);
        var outside = await RunProbe(Path.Combine(ProbeOutDir, "drprobe-out.exe"), ct);
        Console.WriteLine($"  captured probe : {Summarize(inside)}");
        Console.WriteLine($"  control probe  : {Summarize(outside)}");

        var checks = new List<(string name, bool ok)>();
        bool wg = st.Mode == nameof(RouteMode.WireGuard);
        checks.Add(("captured probe reaches discord.com over TLS", inside["discord_tls_ok"] == "true"));
        checks.Add(("control probe keeps the ISP egress IP", outside["tcp_ok"] == "true" && outside["tcp_warp"] != "on"));
        if (wg)
        {
            checks.Add(("captured TCP leaves through the tunnel (different egress IP)", inside["tcp_ip"] != outside["tcp_ip"] && inside["tcp_ip"] != ""));
            if (st.CaptureUdp) checks.Add(("captured UDP leaves through the tunnel", inside["udp_ip"] != outside["udp_ip"] && inside["udp_ip"] != ""));
        }
        else
        {
            checks.Add(("dpi mode keeps the ISP egress IP for captured TCP", inside["tcp_ip"] == outside["tcp_ip"]));
        }
        checks.Add(("control probe UDP works", outside["udp_ok"] == "true"));

        using (var health = new HealthMonitor(st.SocksPort, st.SocksUser, st.SocksPassword, st.ClashPort, st.ClashSecret))
        {
            var s = await health.SampleAsync(() => (0, 0), udpProbes: 20, ct);
            Console.WriteLine($"  engine health  : TCP {(s.TcpOk ? $"{s.TcpMs:F0} ms" : "FAIL " + s.TcpError)}, UDP loss {s.UdpLossPercent:F0}% avg {s.UdpAvgMs?.ToString("F0") ?? "-"} ms");
            checks.Add(("engine answers HTTPS to discord.com", s.TcpOk));
        }

        var discord = DiscordLocator.FindProcesses(DiscordLocator.FindInstalls());
        Console.WriteLine($"  Discord processes running: {discord.Count} (voice test is manual: join a voice channel, see docs/INTEGRATION-TESTS.md IT-05)");

        foreach (var (name, ok) in checks) Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name}");
        return checks.All(c => c.ok) ? 0 : 3;
    }

    // ---------- desync ----------
    static async Task<int> DesyncAsync(string[] hosts, CancellationToken ct)
    {
        if (hosts.Length == 0) hosts = ["discord.com", "updates.discord.com"];
        foreach (var host in hosts)
        {
            var ip = IPAddress.Parse((await BlockingProbe.ResolveDohAsync(host, ct)).Order().First());
            Console.WriteLine($"{host} ({ip})");
            var plain = await BlockingProbe.CheckTlsAsync(host, ip, TlsMode.Plain, ct);
            Console.WriteLine($"  {"plain",-26} {(plain.Ok ? "OK  " : "FAIL")} {plain.Ms,6:F0} ms  {(plain.Ok ? "" : plain.Detail)}");
            foreach (var s in Core.Desync.DesyncStrategy.Catalog)
            {
                var r = await BlockingProbe.CheckTlsAsync(host, ip, s, ct);
                Console.WriteLine($"  {s.Name,-26} {(r.Ok ? "OK  " : "FAIL")} {r.Ms,6:F0} ms  {(r.Ok ? r.Detail : r.Detail)}");
            }
        }
        return 0;
    }

    // ---------- plan ----------
    static async Task<int> PlanAsync(Opts o, CancellationToken ct)
    {
        var bin = Path.Combine(EnginesDir, "bin");
        await using var relay = new Core.Desync.DesyncRelay(Console.WriteLine);
        relay.Start();
        Core.WireGuard.WireGuardConfig? wg = null; string? wgIp = null;
        if (o.Value("--wg") is { } wgPath)
        {
            wg = Core.WireGuard.WireGuardConfig.Parse(await File.ReadAllTextAsync(wgPath, ct));
            wgIp = (await Dns.GetHostAddressesAsync(wg.Peers[0].EndpointHost, System.Net.Sockets.AddressFamily.InterNetwork, ct))[0].ToString();
        }
        var ladder = HostPlanner.Ladder(notBlocked: false, canSpoof: IsAdmin(), hasTunnel: wg is not null)
            .Where(m => o.Value("--only") is not { } only || m.Kind.ToString().Equals(only, StringComparison.OrdinalIgnoreCase)).ToList();
        Console.WriteLine($"Ladder: {string.Join(", ", ladder.Select(m => m.Name))}");
        IReadOnlyList<HostChoice> choices;
        await using (var trial = await TrialEngine.StartAsync(bin, RuntimeDir, ladder, "1.1.1.1", relay, wg, wgIp, Console.WriteLine, ct))
            choices = await HostPlanner.ChooseAsync(DiscordHosts.Critical, ladder, trial.CheckAsync, Console.WriteLine, ct);
        var (def, routes) = HostPlanner.Routes(choices);
        Console.WriteLine($"Default: {def.Name}; routes: {(routes.Count == 0 ? "none" : string.Join("; ", routes.Select(r => $"{string.Join(", ", r.Domains)} -> {r.Method.Name}")))}");

        // The engine as the service would run it, without ProxiFyre: every name fetched through its route.
        await using var orch = new Orchestrator(new RunOptions(RouteMode.Dpi, bin, RuntimeDir, o.Value("--wg"),
            StartProxiFyre: false, HostRoutes: routes, DefaultMethod: def, Relay: relay), Console.WriteLine);
        await orch.StartAsync(ct);
        foreach (var c in await orch.CheckCriticalHostsAsync(ct))
            Console.WriteLine($"Engine check: {c.Host} {(c.Ok ? $"OK ({c.Ms:F0} ms)" : $"FAIL ({c.Error})")}");
        Console.WriteLine($"Relay: {relay.Connections} connections, {relay.Failures} ended early");
        foreach (var v in await VoiceProbe.CheckAsync(ct))
            Console.WriteLine($"Voice check: {v.Region} {v.Ip} {(v.Ok ? $"OK ({v.Ms:F0} ms)" : $"FAIL ({v.Error})")}");
        return 0;
    }

    // ---------- report ----------
    static async Task<int> ReportAsync(CancellationToken ct)
    {
        Console.WriteLine(await NetworkReport.RunAsync("cli", null, step => Console.Error.WriteLine("  checking " + step), ct));
        return 0;
    }

    // ---------- bench ----------
    static async Task<int> BenchAsync(Opts o, CancellationToken ct)
    {
        var tcp = !o.Has("--udp");
        var gw = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().GatewayAddresses)
            .Select(g => g.Address).FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            ?? throw new InvalidOperationException("no default gateway; pass --target ip:port");
        var target = IPEndPoint.Parse(o.Value("--target") ?? $"{gw}:{(tcp ? 80 : 53)}");
        var count = int.Parse(o.Value("--count") ?? "500");
        var r = tcp
            ? await PathBench.TcpConnectAsync(target, count, TimeSpan.FromMilliseconds(10), ct)
            : await PathBench.UdpAsync(target, count, TimeSpan.FromMilliseconds(10), ct);
        Console.Write(tcp ? "TCP connect " : "UDP ");
        var engine = Process.GetProcessesByName("ProxiFyre").Length > 0 ? "ProxiFyre RUNNING" : "ProxiFyre not running";
        Console.WriteLine($"{r.Target}  n={r.Sent} lost={r.Lost}  median {r.Median} ms  p95 {r.P95} ms  p99 {r.P99} ms  max {r.Max} ms  ({engine})");
        if (o.Value("--out") is { } outFile)
            await File.WriteAllTextAsync(outFile, JsonSerializer.Serialize(new { engine, r }), ct);
        return 0;
    }

    static async Task<Dictionary<string, string>> RunProbe(string exe, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        using var p = Process.Start(psi)!;
        var json = await p.StandardOutput.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        return JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? [];
    }

    static string Summarize(Dictionary<string, string> r) =>
        $"tcp {r.GetValueOrDefault("tcp_ip")} warp={r.GetValueOrDefault("tcp_warp")} | discord TLS {(r.GetValueOrDefault("discord_tls_ok") == "true" ? "ok" : "FAIL")} | udp egress {r.GetValueOrDefault("udp_ip")}";

    static string Kb(long b) => b < 1024 * 1024 ? $"{b / 1024.0,7:F1} KB" : $"{b / 1048576.0,7:F1} MB";

    static bool IsAdmin() => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    sealed class Opts(string[] a)
    {
        public bool Has(string flag) => a.Contains(flag, StringComparer.OrdinalIgnoreCase);
        public string? Value(string flag)
        {
            var i = Array.FindIndex(a, x => x.Equals(flag, StringComparison.OrdinalIgnoreCase));
            return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
        }
    }
}
