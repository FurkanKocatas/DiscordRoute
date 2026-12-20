using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Threading;
using DiscordRoute.Core.Engines;
using DiscordRoute.Core.Updates;

namespace DiscordRoute.App;

/// <summary>
/// Update notifier. The installed copy checks GitHub every 6 hours (setting, on by default); a manual
/// check works from any copy. "Update" downloads DiscordRoute.exe of the new release, accepts it only
/// if its SHA256 matches the release's SHA256SUMS.txt, its file version matches the release tag and,
/// once DiscordRoute is code-signed, it is signed by the same publisher. Then it starts the download,
/// whose <see cref="Updater"/> upgrades the installed copy after one UAC prompt and closes this window.
/// The verified file stays open (no writing or replacing) until this process ends.
/// </summary>
sealed class UpdateService
{
    public enum Phase { Idle, Checking, UpToDate, Available, Downloading, WaitingForApproval, Failed }

    public Phase State { get; private set; }
    public UpdateInfo? Available { get; private set; }
    public string? Error { get; private set; }
    /// <summary>Loc key of a note shown with an available update (e.g. the last attempt did not finish).</summary>
    public string? NoteKey { get; private set; }
    public double Progress { get; private set; }
    public event Action? Changed;

    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromHours(1) };
    FileStream? _held;

    public static Version Current => UpdateChecker.Normalize(typeof(UpdateService).Assembly.GetName().Version ?? new Version(0, 0, 0));
    public static string UpdatesDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DiscordRoute", "updates");
    static bool IsInstalledCopy => string.Equals(Path.GetFullPath(AppPaths.CurrentExe), AppPaths.InstalledExe, StringComparison.OrdinalIgnoreCase);

    /// <summary>Checks every 6 hours from the installed copy; shows a release seen by an earlier check right away.</summary>
    public void StartAutomatic()
    {
        if (!IsInstalledCopy) return;
        CleanUpDownloads();
        if (UserPrefs.LatestSeen is { } tag && UpdateChecker.ParseTag(tag) is { } seen && seen > Current)
        {
            Available = new UpdateInfo(seen, tag, new Uri($"{UpdateChecker.DefaultReleases}/tag/{tag}"));
            Set(Phase.Available);
        }
        _timer.Tick += async (_, _) => await AutomaticCheckAsync();
        _timer.Start();
        var first = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        first.Tick += async (_, _) => { first.Stop(); await AutomaticCheckAsync(); };
        first.Start();
    }

    /// <summary>
    /// How often the installed copy asks GitHub. The timer wakes every hour, so the bar sits half an hour
    /// lower: the sixth wake after a check passes it, not the seventh.
    /// </summary>
    public static readonly TimeSpan AutomaticInterval = TimeSpan.FromHours(6);

    async Task AutomaticCheckAsync()
    {
        if (!UserPrefs.CheckForUpdates || DateTime.UtcNow - UserPrefs.LastUpdateCheck < AutomaticInterval - TimeSpan.FromMinutes(30)) return;
        await CheckAsync(manual: false);
    }

    public async Task CheckAsync(bool manual)
    {
        if (State is Phase.Checking or Phase.Downloading or Phase.WaitingForApproval) return;
        var before = State;
        Error = null;
        Set(Phase.Checking);
        try
        {
            using var checker = NewChecker();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var latest = await checker.LatestAsync(cts.Token);
            UserPrefs.LastUpdateCheck = DateTime.UtcNow;
            UserPrefs.LatestSeen = latest.Tag;
            if (latest.Version > Current)
            {
                if (Available?.Version != latest.Version) NoteKey = null;
                Available = latest;
                Set(Phase.Available);
            }
            else
            {
                Available = null;
                NoteKey = null;
                Set(Phase.UpToDate);
            }
        }
        catch (Exception e) when (IsExpected(e))
        {
            Error = Message(e);
            // An update found earlier stays offered (its banner must not turn into "update failed");
            // otherwise a manual check says why it failed and an automatic one fails quietly.
            Set(Available is not null ? Phase.Available : manual ? Phase.Failed : before == Phase.Checking ? Phase.Idle : before);
        }
    }

    /// <summary>Downloads, verifies and starts the new version (see the class summary).</summary>
    public async Task InstallAsync()
    {
        if (Available is not { } u || State is Phase.Checking or Phase.Downloading or Phase.WaitingForApproval) return;
        Error = null;
        NoteKey = null;
        Progress = 0;
        Set(Phase.Downloading);

        // The release the last check saw may have been followed by another one since (2026-12-20: a click
        // installed 0.3.4 while 0.3.5 was out, and the banner came straight back). Ask once more and take
        // the newest; if GitHub does not answer, the release already known is still a valid update.
        try
        {
            using var checker = NewChecker();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var latest = await checker.LatestAsync(cts.Token);
            UserPrefs.LastUpdateCheck = DateTime.UtcNow;
            UserPrefs.LatestSeen = latest.Tag;
            if (latest.Version > u.Version) { Available = u = latest; Changed?.Invoke(); }
        }
        catch (Exception e) when (IsExpected(e)) { }

        var file = Path.Combine(UpdatesDir, $"DiscordRoute-{u.Version.ToString(3)}.exe");
        try
        {
            string hash;
            using (var checker = NewChecker())
            using (var cts = new CancellationTokenSource(TimeSpan.FromMinutes(15)))
            {
                var progress = new Progress<double>(p =>
                {
                    if ((int)(p * 100) == (int)(Progress * 100)) return;
                    Progress = p;
                    Changed?.Invoke();
                });
                hash = await checker.DownloadAsync(u, "DiscordRoute.exe", file, progress, cts.Token);
            }

            // Hold the verified file: nothing can rewrite or replace it while it starts and installs.
            _held?.Dispose();
            _held = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (UpdateChecker.Sha256(_held) != hash) throw new UpdateException("the file changed after it was downloaded");
            var fv = FileVersionInfo.GetVersionInfo(file);
            if (new Version(fv.FileMajorPart, fv.FileMinorPart, fv.FileBuildPart) != u.Version)
                throw new UpdateException($"the file is version {fv.FileMajorPart}.{fv.FileMinorPart}.{fv.FileBuildPart}, not {u.Version.ToString(3)}");
            CheckPublisher(file);

            Set(Phase.WaitingForApproval);
            using var p = Process.Start(new ProcessStartInfo(file) { UseShellExecute = true })
                          ?? throw new UpdateException("the new version did not start");
            // On success the installer closes this window. Still here after the new copy exits means
            // the UAC prompt was declined or the install failed: the current version keeps running.
            await p.WaitForExitAsync();
            ReleaseHeld();
            NoteKey = "Update.NotFinished";
            Set(Phase.Available);
        }
        catch (Exception e) when (IsExpected(e) || e is Win32Exception)
        {
            ReleaseHeld();
            try { if (File.Exists(file)) File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            Error = Message(e);
            Set(Phase.Failed);
        }
    }

    /// <summary>
    /// Today the releases are unsigned and SHA256SUMS.txt is the check. Once this copy is signed, an
    /// update must carry a valid signature from the same publisher.
    /// </summary>
    static void CheckPublisher(string file)
    {
        var mine = Authenticode.Verify(AppPaths.CurrentExe);
        if (!mine.Valid) return;
        var theirs = Authenticode.Verify(file);
        if (!theirs.Valid || !string.Equals(theirs.Subject, mine.Subject, StringComparison.Ordinal))
            throw new UpdateException("the update is not signed by the same publisher");
    }

    /// <summary>Removes downloads of versions this copy already has (or newer ones that never installed).</summary>
    static void CleanUpDownloads()
    {
        try
        {
            if (!Directory.Exists(UpdatesDir)) return;
            foreach (var f in Directory.EnumerateFiles(UpdatesDir))
                try { File.Delete(f); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    void ReleaseHeld()
    {
        _held?.Dispose();
        _held = null;
    }

    static UpdateChecker NewChecker() => new($"DiscordRoute/{Current.ToString(3)} (update check; +{UpdateChecker.DefaultReleases})");

    static bool IsExpected(Exception e) =>
        e is UpdateException or HttpRequestException or TaskCanceledException or OperationCanceledException or IOException or UnauthorizedAccessException;

    static string Message(Exception e) => e switch
    {
        TaskCanceledException or OperationCanceledException => "timed out",
        HttpRequestException h => h.HttpRequestError switch
        {
            HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError => "no connection to GitHub",
            _ => h.Message,
        },
        _ => e.Message,
    };

    void Set(Phase p)
    {
        State = p;
        Changed?.Invoke();
    }

    /// <summary>Set for the preview: no tray notification, no saved preferences.</summary>
    public bool Quiet { get; private set; }

    /// <summary>Preview aid: show a pretend update without any network access.</summary>
    public void ShowForPreview(Version v)
    {
        Quiet = true;
        Available = new UpdateInfo(v, "v" + v.ToString(3), new Uri($"{UpdateChecker.DefaultReleases}/tag/v{v.ToString(3)}"));
        Set(Phase.Available);
    }
}
