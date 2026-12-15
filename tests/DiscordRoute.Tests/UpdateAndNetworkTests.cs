using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using DiscordRoute.Core.Runtime;
using DiscordRoute.Core.Updates;

namespace DiscordRoute.Tests;

public class UpdateCheckerTests
{
    [Theory]
    [InlineData("v0.2.0", "0.2.0")]
    [InlineData("v10.0.31", "10.0.31")]
    [InlineData("v1.2", null)]
    [InlineData("v1.2.3-beta", null)]
    [InlineData("v1.2.3.4", null)]
    [InlineData("0.2.0", null)]
    public void Release_tags_parse_only_as_plain_versions(string tag, string? expected) =>
        Assert.Equal(expected, UpdateChecker.ParseTag(tag)?.ToString());

    [Fact]
    public void Assembly_version_equals_its_tag()
    {
        Assert.Equal(new Version(0, 2, 0), UpdateChecker.Normalize(new Version(0, 2, 0, 0)));
        Assert.False(UpdateChecker.ParseTag("v0.2.0") > UpdateChecker.Normalize(new Version(0, 2, 0, 0)));
        Assert.True(UpdateChecker.ParseTag("v0.10.0") > UpdateChecker.Normalize(new Version(0, 9, 9, 0)));
    }

    [Fact]
    public void Checksum_file_lines_are_read_with_both_line_endings_and_binary_marks()
    {
        var a = new string('a', 64); var b = new string('B', 64);
        var sums = UpdateChecker.ParseSums($"{a}  DiscordRoute.exe\r\n{b} *DiscordRoute-macOS-arm64.zip\njunk line\n\n");
        Assert.Equal(a, sums["DiscordRoute.exe"]);
        Assert.Equal(b.ToLowerInvariant(), sums["DiscordRoute-macOS-arm64.zip"]);
        Assert.Equal(2, sums.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Latest_release_comes_from_the_redirect(bool absoluteLocation)
    {
        using var server = new FakeReleases();
        server.LatestRedirect = absoluteLocation ? $"{server.Base}/tag/v1.4.0" : "/owner/repo/releases/tag/v1.4.0";
        using var c = new UpdateChecker("test", server.Base);
        var latest = await c.LatestAsync(CancellationToken.None);
        Assert.Equal(new Version(1, 4, 0), latest.Version);
        Assert.Equal("v1.4.0", latest.Tag);
        Assert.NotNull(await c.CheckAsync(new Version(1, 3, 9, 0), CancellationToken.None));
        Assert.Null(await c.CheckAsync(new Version(1, 4, 0, 0), CancellationToken.None));
        Assert.Null(await c.CheckAsync(new Version(2, 0, 0), CancellationToken.None));
    }

    [Theory]
    [InlineData(null)]                                   // 200 instead of a redirect
    [InlineData("/owner/repo/releases")]                 // a repository without releases
    [InlineData("/owner/repo/releases/tag/v2.0.0-rc1")]  // not a plain version
    public async Task Anything_but_a_release_redirect_is_an_error(string? location)
    {
        using var server = new FakeReleases { LatestRedirect = location };
        using var c = new UpdateChecker("test", server.Base);
        await Assert.ThrowsAsync<UpdateException>(() => c.LatestAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_download_matching_the_checksum_file_is_kept()
    {
        using var server = new FakeReleases();
        var body = RandomNumberGenerator.GetBytes(300_000);
        server.Publish("v1.4.0", "DiscordRoute.exe", body, Hex(SHA256.HashData(body)));
        using var c = new UpdateChecker("test", server.Base);
        var dir = Directory.CreateTempSubdirectory("dr-upd-").FullName;
        try
        {
            var file = Path.Combine(dir, "DiscordRoute-1.4.0.exe");
            var reports = new List<double>();
            var hash = await c.DownloadAsync(Info("v1.4.0"), "DiscordRoute.exe", file, new SyncProgress(reports.Add), CancellationToken.None);
            Assert.Equal(Hex(SHA256.HashData(body)), hash);
            Assert.Equal(body, await File.ReadAllBytesAsync(file));
            Assert.NotEmpty(reports);
            Assert.Equal(1.0, reports[^1], 3);
            Assert.False(File.Exists(file + ".partial"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task A_download_that_does_not_match_is_deleted()
    {
        using var server = new FakeReleases();
        var body = RandomNumberGenerator.GetBytes(50_000);
        server.Publish("v1.4.0", "DiscordRoute.exe", body, new string('0', 64));
        using var c = new UpdateChecker("test", server.Base);
        var dir = Directory.CreateTempSubdirectory("dr-upd-").FullName;
        try
        {
            var file = Path.Combine(dir, "DiscordRoute-1.4.0.exe");
            var e = await Assert.ThrowsAsync<UpdateException>(() => c.DownloadAsync(Info("v1.4.0"), "DiscordRoute.exe", file, null, CancellationToken.None));
            Assert.Contains("does not match", e.Message);
            Assert.Empty(Directory.EnumerateFiles(dir));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task An_asset_missing_from_the_checksum_file_or_the_release_is_refused()
    {
        using var server = new FakeReleases();
        var body = RandomNumberGenerator.GetBytes(1000);
        server.Publish("v1.4.0", "other.zip", body, Hex(SHA256.HashData(body)));
        using var c = new UpdateChecker("test", server.Base);
        var dir = Directory.CreateTempSubdirectory("dr-upd-").FullName;
        try
        {
            var file = Path.Combine(dir, "x.exe");
            var e = await Assert.ThrowsAsync<UpdateException>(() => c.DownloadAsync(Info("v1.4.0"), "DiscordRoute.exe", file, null, CancellationToken.None));
            Assert.Contains("not listed", e.Message);
            server.Sums("v1.4.0", $"{Hex(SHA256.HashData(body))}  DiscordRoute.exe\n");   // listed, but the file is not there
            e = await Assert.ThrowsAsync<UpdateException>(() => c.DownloadAsync(Info("v1.4.0"), "DiscordRoute.exe", file, null, CancellationToken.None));
            Assert.Contains("404", e.Message);
            await Assert.ThrowsAsync<UpdateException>(() => c.DownloadAsync(Info("v9.9.9"), "DiscordRoute.exe", file, null, CancellationToken.None));
            Assert.Empty(Directory.EnumerateFiles(dir));
        }
        finally { Directory.Delete(dir, true); }
    }

    static UpdateInfo Info(string tag) => new(UpdateChecker.ParseTag(tag)!, tag, new Uri("https://example.invalid/" + tag));
    static string Hex(byte[] b) => Convert.ToHexStringLower(b);

    sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    /// <summary>Minimal HTTP/1.1 server on loopback that answers like GitHub's releases pages.</summary>
    sealed class FakeReleases : IDisposable
    {
        readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        readonly CancellationTokenSource _cts = new();
        readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
        public string Base { get; }
        /// <summary>Location of /latest; null answers 200 without a redirect.</summary>
        public string? LatestRedirect { get; set; }

        public FakeReleases()
        {
            _listener.Start();
            Base = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/owner/repo/releases";
            LatestRedirect = Base + "/tag/v1.4.0";
            _ = Task.Run(AcceptAsync);
        }

        public void Publish(string tag, string asset, byte[] body, string sha256)
        {
            lock (_files) _files[$"/owner/repo/releases/download/{tag}/{asset}"] = body;
            Sums(tag, $"{sha256}  {asset}\r\n");
        }

        public void Sums(string tag, string text)
        {
            lock (_files)
            {
                _files[$"/owner/repo/releases/download/{tag}/SHA256SUMS.txt"] = Encoding.UTF8.GetBytes(text);
                foreach (var k in _files.Keys.Where(k => k.StartsWith($"/owner/repo/releases/download/{tag}/", StringComparison.Ordinal) && !k.EndsWith("SHA256SUMS.txt")).ToList())
                    if (!text.Contains(k[(k.LastIndexOf('/') + 1)..])) _files.Remove(k);
            }
        }

        async Task AcceptAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch (Exception) { return; }
                _ = Task.Run(() => ServeAsync(client));
            }
        }

        async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    var head = new StringBuilder();
                    var one = new byte[1];
                    while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && await stream.ReadAsync(one) == 1)
                        head.Append((char)one[0]);
                    var path = head.ToString().Split(' ')[1];
                    string status; byte[] body = []; var extra = "";
                    if (path == "/owner/repo/releases/latest")
                    {
                        if (LatestRedirect is null) { status = "200 OK"; body = "<html></html>"u8.ToArray(); }
                        else { status = "302 Found"; extra = $"Location: {LatestRedirect}\r\n"; }
                    }
                    else
                    {
                        byte[]? f;
                        lock (_files) _files.TryGetValue(path, out f);
                        if (f is null) status = "404 Not Found";
                        else { status = "200 OK"; body = f; }
                    }
                    var header = $"HTTP/1.1 {status}\r\n{extra}Content-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(header));
                    await stream.WriteAsync(body);
                }
                catch (Exception) { }
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
        }
    }
}

public class NetworkWatcherTests
{
    [Fact]
    public void Only_a_different_network_counts_as_a_change()
    {
        var current = "Wi-Fi: gateway 192.168.1.1 (AABBCCDDEEFF) subnet 192.168.1.0/24";
        using var w = new NetworkWatcher(() => current, TimeSpan.FromSeconds(30));
        var events = new List<(string From, string To)>();
        w.Changed += (a, b) => events.Add((a, b));

        w.CheckNow();                         // same network: nothing
        Assert.Empty(events);

        current = "";                         // offline: not a change
        w.CheckNow();
        Assert.Empty(events);
        Assert.StartsWith("Wi-Fi", w.Last);

        current = "Wi-Fi: gateway 192.168.1.1 (AABBCCDDEEFF) subnet 192.168.1.0/24";
        w.CheckNow();                         // back on the same network: nothing
        Assert.Empty(events);

        var hotspot = "Wi-Fi: gateway 172.20.10.1 (112233445566) subnet 172.20.10.0/28";
        current = hotspot;
        w.CheckNow();
        Assert.Single(events);
        Assert.Equal(hotspot, events[0].To);
        Assert.StartsWith("Wi-Fi: gateway 192.168.1.1", events[0].From);

        w.CheckNow();                         // still the hotspot
        Assert.Single(events);
    }

    [Fact]
    public void Starting_offline_then_connecting_is_a_change()
    {
        var current = "";
        using var w = new NetworkWatcher(() => current, TimeSpan.FromSeconds(30));
        string? to = null;
        w.Changed += (_, b) => to = b;
        current = "Ethernet: gateway 10.0.0.1 subnet 10.0.0.0/24";
        w.CheckNow();
        Assert.Equal(current, to);
    }

    [Fact]
    public async Task A_burst_of_events_is_checked_once_after_it_settles()
    {
        int reads = 0;
        var current = "A";
        using var w = new NetworkWatcher(() => { Interlocked.Increment(ref reads); return current; }, TimeSpan.FromMilliseconds(300));
        var changed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        w.Changed += (_, b) => changed.TrySetResult(b);
        var before = reads;                   // the constructor reads once
        current = "B";
        for (int i = 0; i < 10; i++) { w.Poke(); await Task.Delay(20); }
        Assert.Equal(before, reads);          // nothing checked during the burst
        Assert.Equal("B", await changed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        await Task.Delay(400);
        Assert.Equal(before + 1, reads);      // exactly one check for the whole burst
    }

    [Fact]
    public void A_failing_network_read_counts_as_offline()
    {
        var fail = false;
        using var w = new NetworkWatcher(() => fail ? throw new System.Net.NetworkInformation.NetworkInformationException() : "A", TimeSpan.FromSeconds(30));
        var fired = false;
        w.Changed += (_, _) => fired = true;
        fail = true;
        w.CheckNow();
        Assert.False(fired);
        Assert.Equal("A", w.Last);
    }

    [Theory]
    [InlineData("192.168.1.37", 24, "192.168.1.0/24")]
    [InlineData("172.20.10.5", 28, "172.20.10.0/28")]
    [InlineData("10.1.2.3", 32, "10.1.2.3/32")]
    [InlineData("10.1.2.3", 0, "0.0.0.0/0")]
    public void Subnets_are_written_in_cidr_form(string ip, int prefix, string expected) =>
        Assert.Equal(expected, NetworkFingerprint.Subnet(IPAddress.Parse(ip), prefix));

    [Fact]
    public void The_real_fingerprint_can_be_read_here()
    {
        var a = NetworkFingerprint.Compute();
        var b = NetworkFingerprint.Compute();
        Assert.Equal(a, b);                   // stable while nothing changes
        Assert.DoesNotContain("Loopback", a);
    }
}
