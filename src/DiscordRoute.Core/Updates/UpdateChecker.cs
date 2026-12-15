using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DiscordRoute.Core.Updates;

/// <summary>A published release: its version, tag (v1.2.3) and release page.</summary>
public sealed record UpdateInfo(Version Version, string Tag, Uri Page);

public sealed class UpdateException(string message) : Exception(message);

/// <summary>
/// Finds and downloads DiscordRoute releases from GitHub without the REST API: its limit of 60
/// requests an hour is per IP address, which a whole office or a carrier-grade NAT can share.
/// <c>/releases/latest</c> redirects to <c>/releases/tag/vX.Y.Z</c>, and assets download from
/// <c>/releases/download/vX.Y.Z/name</c>. A download is accepted only when its SHA256 matches the
/// release's <c>SHA256SUMS.txt</c>; callers add their own platform checks (file version, signer).
/// </summary>
public sealed partial class UpdateChecker : IDisposable
{
    public const string DefaultReleases = "https://github.com/FurkanKocatas/DiscordRoute/releases";
    public const string SumsFile = "SHA256SUMS.txt";
    const long MaxSumsBytes = 64 * 1024;
    public const long MaxAssetBytes = 512L * 1024 * 1024;

    readonly string _base;
    readonly HttpClient _noRedirect, _follow;

    /// <param name="releasesBase">The repository's releases URL; tests point it at a local server.</param>
    public UpdateChecker(string userAgent, string releasesBase = DefaultReleases)
    {
        _base = releasesBase.TrimEnd('/');
        _noRedirect = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
        _follow = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        foreach (var c in new[] { _noRedirect, _follow })
            c.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
    }

    /// <summary>The latest published release (GitHub never points "latest" at a draft or pre-release).</summary>
    public async Task<UpdateInfo> LatestAsync(CancellationToken ct)
    {
        using var resp = await _noRedirect.GetAsync(_base + "/latest", HttpCompletionOption.ResponseHeadersRead, ct);
        var location = resp.Headers.Location;
        if ((int)resp.StatusCode is < 300 or > 399 || location is null)
            throw new UpdateException($"unexpected answer from GitHub (HTTP {(int)resp.StatusCode})");
        if (!location.IsAbsoluteUri) location = new Uri(new Uri(_base + "/"), location);
        var m = TagInPath().Match(location.AbsolutePath);
        if (!m.Success || ParseTag(m.Groups[1].Value) is not { } version)
            throw new UpdateException("no published release found");
        return new UpdateInfo(version, m.Groups[1].Value, location);
    }

    /// <summary>The latest release when it is newer than <paramref name="current"/>, else null.</summary>
    public async Task<UpdateInfo?> CheckAsync(Version current, CancellationToken ct)
    {
        var latest = await LatestAsync(ct);
        return latest.Version > Normalize(current) ? latest : null;
    }

    /// <summary>v1.2.3 to 1.2.3; anything else (pre-release suffixes, four parts) is not a release tag.</summary>
    public static Version? ParseTag(string tag)
    {
        var m = TagRegex().Match(tag);
        return m.Success ? new Version(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value)) : null;
    }

    /// <summary>Major.minor.patch only, so an assembly version 0.2.0.0 equals the tag v0.2.0.</summary>
    public static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    /// <summary>Reads SHA256SUMS.txt lines ("hash  name" or "hash *name", LF or CRLF) into name to lowercase hash.</summary>
    public static Dictionary<string, string> ParseSums(string text)
    {
        var sums = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in text.Split('\n'))
        {
            var m = SumsLine().Match(raw.TrimEnd('\r'));
            if (m.Success) sums[m.Groups[2].Value] = m.Groups[1].Value.ToLowerInvariant();
        }
        return sums;
    }

    /// <summary>
    /// Downloads <paramref name="asset"/> of release <paramref name="u"/> to <paramref name="destFile"/>
    /// and returns its SHA256. Throws <see cref="UpdateException"/> when the asset is not listed in the
    /// release's checksum file or does not match it; nothing is left at <paramref name="destFile"/> then.
    /// </summary>
    public async Task<string> DownloadAsync(UpdateInfo u, string asset, string destFile, IProgress<double>? progress, CancellationToken ct)
    {
        var sums = ParseSums(await GetSmallAsync($"{_base}/download/{u.Tag}/{SumsFile}", ct));
        if (!sums.TryGetValue(asset, out var expected))
            throw new UpdateException($"{asset} is not listed in {SumsFile}");

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destFile))!);
        var partial = destFile + ".partial";
        try
        {
            using var resp = await _follow.GetAsync($"{_base}/download/{u.Tag}/{Uri.EscapeDataString(asset)}", HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode) throw new UpdateException($"download failed (HTTP {(int)resp.StatusCode})");
            var total = resp.Content.Headers.ContentLength;
            if (total > MaxAssetBytes) throw new UpdateException("the download is larger than expected");

            string actual;
            await using (var src = await resp.Content.ReadAsStreamAsync(ct))
            await using (var dst = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var buf = new byte[81920];
                long done = 0;
                int n;
                while ((n = await src.ReadAsync(buf, ct)) > 0)
                {
                    done += n;
                    if (done > MaxAssetBytes) throw new UpdateException("the download is larger than expected");
                    sha.AppendData(buf, 0, n);
                    await dst.WriteAsync(buf.AsMemory(0, n), ct);
                    if (total > 0) progress?.Report((double)done / total.Value);
                }
                actual = Convert.ToHexStringLower(sha.GetHashAndReset());
            }
            if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new UpdateException($"the download does not match {SumsFile}");
            File.Move(partial, destFile, overwrite: true);
            return actual;
        }
        finally
        {
            try { if (File.Exists(partial)) File.Delete(partial); } catch (IOException) { }
        }
    }

    /// <summary>SHA256 of a stream from its start, as lowercase hex (used to re-check a held file).</summary>
    public static string Sha256(Stream s)
    {
        s.Position = 0;
        return Convert.ToHexStringLower(SHA256.HashData(s));
    }

    async Task<string> GetSmallAsync(string url, CancellationToken ct)
    {
        using var resp = await _follow.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode) throw new UpdateException($"{SumsFile} not found (HTTP {(int)resp.StatusCode})");
        await using var s = await resp.Content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buf = new byte[8192];
        int n;
        while ((n = await s.ReadAsync(buf, ct)) > 0)
        {
            if (ms.Length + n > MaxSumsBytes) throw new UpdateException($"{SumsFile} is too large");
            ms.Write(buf, 0, n);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    [GeneratedRegex(@"/releases/tag/(v\d{1,5}\.\d{1,5}\.\d{1,5})$")]
    private static partial Regex TagInPath();

    [GeneratedRegex(@"^v(\d{1,5})\.(\d{1,5})\.(\d{1,5})$")]
    private static partial Regex TagRegex();

    [GeneratedRegex(@"^([0-9a-fA-F]{64}) [ *]([^\s/\\]+)$")]
    private static partial Regex SumsLine();

    public void Dispose()
    {
        _noRedirect.Dispose();
        _follow.Dispose();
    }
}
