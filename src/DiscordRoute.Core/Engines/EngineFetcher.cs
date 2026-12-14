using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DiscordRoute.Core.Engines;

/// <summary>One pinned third-party binary. engines/engines.lock.json is the single source of truth.</summary>
public sealed class EngineArtifact
{
    public required string Name { get; init; }
    public required string Version { get; init; }
    /// <summary>.NET runtime identifier the binary is for: win-x64, osx-arm64 or osx-x64.</summary>
    public required string Platform { get; init; }
    public required string Url { get; init; }
    /// <summary>Pinned SHA256 (hex). Empty means "not pinned yet": fetch refuses unless --pin is given.</summary>
    public string Sha256 { get; set; } = "";
    /// <summary>Publisher's checksum file, checked in addition to the pin when present.</summary>
    public string? Sha256Url { get; init; }
    /// <summary>Required Authenticode signer substring (e.g. "O=NT Kernel Resources"); null for unsigned upstreams.</summary>
    public string? SignerContains { get; init; }
    public required string License { get; init; }
    public required string LicenseUrl { get; init; }
    public string? Notes { get; init; }
    /// <summary>For zip/tar.gz assets: folder under engines/bin to extract into.</summary>
    public string? ExtractTo { get; init; }
}

public sealed class EngineLock
{
    public List<EngineArtifact> Artifacts { get; init; } = [];

    /// <summary>
    /// Lock file platform of this machine. Windows builds are x64 only (as before the lock file had
    /// platforms); on macOS the native architecture is used, so an x64 app under Rosetta still gets
    /// the arm64 engine.
    /// </summary>
    public static string CurrentPlatform =>
        OperatingSystem.IsWindows() ? "win-x64"
        : OperatingSystem.IsMacOS() ? (RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "osx-arm64" : "osx-x64")
        : "unsupported";

    /// <summary>Every artifact pinned for one platform.</summary>
    public IEnumerable<EngineArtifact> For(string platform) => Artifacts.Where(a => a.Platform == platform);

    /// <summary>The one artifact with this name for this platform; throws when it is missing or listed twice.</summary>
    public EngineArtifact Get(string name, string platform) => Artifacts.Single(a => a.Name == name && a.Platform == platform);

    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static EngineLock Load(string path) => Parse(File.ReadAllText(path));
    public static EngineLock Parse(string json) =>
        JsonSerializer.Deserialize<EngineLock>(json, Json) ?? throw new InvalidDataException("engines.lock.json");

    public void Save(string path) => File.WriteAllText(path, JsonSerializer.Serialize(this, Json) + Environment.NewLine);
}

public sealed record FetchReport(string Name, string File, string Sha256, bool PinMatched, bool? SidecarMatched, Authenticode.Result? Signature, string? Error);

public sealed class EngineFetcher(string engineDir, HttpClient http)
{
    public string DownloadDir => Path.Combine(engineDir, "downloads");
    public string BinDir => Path.Combine(engineDir, "bin");

    public async Task<FetchReport> FetchAsync(EngineArtifact a, bool pinIfMissing, CancellationToken ct)
    {
        Directory.CreateDirectory(DownloadDir);
        var file = Path.Combine(DownloadDir, Path.GetFileName(new Uri(a.Url).LocalPath));
        try
        {
            if (!File.Exists(file))
            {
                var tmp = file + ".part";
                await using (var src = await http.GetStreamAsync(a.Url, ct))
                await using (var dst = File.Create(tmp))
                    await src.CopyToAsync(dst, ct);
                File.Move(tmp, file, overwrite: true);
            }

            string hash;
            await using (var fs = File.OpenRead(file))
                hash = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct));

            bool? sidecarOk = null;
            if (a.Sha256Url is not null)
            {
                var text = await http.GetStringAsync(a.Sha256Url, ct);
                // Accept "HASH", "HASH  name" and multi-line checksum lists.
                var line = text.Split('\n').Select(l => l.Trim())
                    .FirstOrDefault(l => l.Contains(Path.GetFileName(file), StringComparison.OrdinalIgnoreCase)) ?? text.Trim();
                var published = line.Split(' ', '\t')[0].Trim();
                sidecarOk = published.Equals(hash, StringComparison.OrdinalIgnoreCase);
            }

            if (string.IsNullOrEmpty(a.Sha256) && pinIfMissing && sidecarOk != false)
                a.Sha256 = hash;
            var pinOk = a.Sha256.Equals(hash, StringComparison.OrdinalIgnoreCase);

            Authenticode.Result? sig = null;
            if (a.SignerContains is not null && OperatingSystem.IsWindows())
                sig = Authenticode.Verify(file);

            string? err = null;
            if (!pinOk) err = string.IsNullOrEmpty(a.Sha256) ? "not pinned (run with --pin after reviewing)" : "SHA256 does not match the pinned value";
            else if (sidecarOk == false) err = "SHA256 does not match the publisher's checksum file";
            else if (a.SignerContains is not null && sig is null)
                err = "Authenticode can only be checked on Windows";
            else if (sig is not null && (!sig.Valid || sig.Subject?.Contains(a.SignerContains!, StringComparison.OrdinalIgnoreCase) != true))
                err = $"Authenticode check failed (status 0x{sig.Status:X8}, signer '{sig.Subject}')";

            if (err is null && a.ExtractTo is not null)
                Extract(file, Path.Combine(BinDir, a.ExtractTo));

            if (err is not null) File.Delete(file); // never keep a file that failed verification
            return new FetchReport(a.Name, file, hash, pinOk, sidecarOk, sig, err);
        }
        catch (Exception e)
        {
            return new FetchReport(a.Name, file, "", false, null, null, e.GetBaseException().Message);
        }
    }

    static void Extract(string archive, string dest)
    {
        if (Directory.Exists(dest)) Directory.Delete(dest, recursive: true);
        Directory.CreateDirectory(dest);
        if (archive.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            ZipFile.ExtractToDirectory(archive, dest);
        }
        else if (archive.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
        {
            using var gz = new GZipStream(File.OpenRead(archive), CompressionMode.Decompress);
            System.Formats.Tar.TarFile.ExtractToDirectory(gz, dest, overwriteFiles: true);
        }
        else return;

        // Flatten a single top-level folder (e.g. sing-box-1.x.y-windows-amd64/).
        var entries = Directory.GetFileSystemEntries(dest);
        if (entries.Length == 1 && Directory.Exists(entries[0]))
        {
            foreach (var e in Directory.GetFileSystemEntries(entries[0]))
            {
                var target = Path.Combine(dest, Path.GetFileName(e));
                if (Directory.Exists(e)) Directory.Move(e, target); else File.Move(e, target);
            }
            Directory.Delete(entries[0]);
        }
    }
}
