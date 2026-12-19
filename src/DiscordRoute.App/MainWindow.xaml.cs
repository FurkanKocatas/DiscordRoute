using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using DiscordRoute.Core.Runtime;

namespace DiscordRoute.App;

public partial class MainWindow : Window
{
    readonly Tray _tray = new();
    readonly UpdateService _updates = new();
    static readonly TimeSpan VisiblePoll = TimeSpan.FromMilliseconds(1500), HiddenPoll = TimeSpan.FromSeconds(5);
    readonly DispatcherTimer _timer = new() { Interval = VisiblePoll };
    bool _refreshing, _refreshAgain;
    RouteStatus? _status;
    RouteSettings? _settings;
    bool _busy, _exiting, _loadingSettings;
    string? _busyKey;            // Loc key of the text shown while busy (install in progress)
    (string Visual, string StateKey, string Detail)? _forced; // a result to keep showing (e.g. setup failed)

    public MainWindow(bool startHidden)
    {
        InitializeComponent();
        using (var ico = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("app.ico")!)
            Icon = System.Windows.Media.Imaging.BitmapFrame.Create(ico, System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
        _tray.OpenRequested += ShowFromTray;
        _tray.ToggleRequested += () => Power_Click(this, new RoutedEventArgs());
        _tray.ExitRequested += ExitApp;
        _tray.UpdateRequested += () => { ShowFromTray(); Update_Click(this, new RoutedEventArgs()); };
        _timer.Tick += async (_, _) => await RefreshAsync();
        _timer.Start();
        // Hidden in the tray only the icon shows the state: a slower poll is enough.
        IsVisibleChanged += (_, _) => _timer.Interval = IsVisible ? VisiblePoll : HiddenPoll;

        // Language dropdown reflects the saved choice; switching re-renders everything at once.
        _loadingSettings = true;
        LanguageBox.SelectedIndex = Loc.Lang == "tr" ? 1 : 0;
        _loadingSettings = false;
        Loc.Changed += async () => { HeaderText.Text = SettingsView.IsVisible ? Loc.T("Header.Settings") : "DiscordRoute"; RefreshWgText(); RenderUpdate(); await RefreshAsync(); };

        _updates.Changed += RenderUpdate;
        RenderUpdate();
        _updates.StartAutomatic();

        ApplyFirstRunDefaults();
        SourceInitialized += (_, _) => DarkTitleBar();
        Loaded += async (_, _) => await RefreshAsync();
        if (startHidden) { ShowInTaskbar = false; WindowState = WindowState.Minimized; Loaded += (_, _) => Hide(); }
    }

    /// <summary>Default "open when I sign in" to on, once the app is installed (never point Run at a dev build).</summary>
    static void ApplyFirstRunDefaults()
    {
        if (UserPrefs.FirstRunDone || !File.Exists(AppPaths.InstalledExe)) return;
        UserPrefs.LaunchAtSignIn = true;
        UserPrefs.FirstRunDone = true;
    }

    public void DisposeTray() => _tray.Dispose();

    // ---------------- state ----------------

    /// <summary>
    /// One refresh at a time. The timer used to start a new status request every 1.5 s even while the
    /// previous one was still waiting (up to 5 s), so a slow service collected several open pipe
    /// connections from one window. A refresh asked for meanwhile runs once the current one ends.
    /// </summary>
    async Task RefreshAsync()
    {
        if (_refreshing) { _refreshAgain = true; return; }
        _refreshing = true;
        try
        {
            do { _refreshAgain = false; await RefreshOnceAsync(); }
            while (_refreshAgain);
        }
        finally { _refreshing = false; }
    }

    async Task RefreshOnceAsync()
    {
        if (_forced is { } f) { Render(f.Visual, f.StateKey, f.Detail); return; }

        if (!PipeClient.ServiceInstalled())
        {
            _status = null;
            Render("setup", "State.Off", Loc.T(_busyKey ?? "Detail.ClickToSetup"));
            ServiceInfo.Text = Loc.T("Settings.ServiceInfo", Loc.T("Svc.NotInstalled"), Loc.T(Installer.DriverInstalled() ? "Drv.Installed" : "Drv.Missing"));
            UninstallButton.Visibility = Visibility.Collapsed;
            return;
        }
        UninstallButton.Visibility = Visibility.Visible;
        var resp = _previewStatus is { } ps ? new PipeResponse(true, Status: ps) : await PipeClient.SendAsync(new PipeRequest("status"));
        _status = resp?.Status;
        ServiceInfo.Text = Loc.T("Settings.ServiceInfo",
            Loc.T(PipeClient.ServiceRunning() ? "Svc.Running" : "Svc.Stopped"),
            Loc.T(Installer.DriverInstalled() ? "Drv.Installed" : "Drv.Missing"));

        if (_status is null) { Render("error", "State.Unavailable", Loc.T("Detail.NotAnswering")); return; }
        var s = _status;
        switch (s.State)
        {
            case RouteState.On:
                Render("on", "State.On", Loc.Detail(s.Detail) + (s.DiscordProcesses > 0 ? "" : "\n" + Loc.T("Detail.StartDiscord")));
                break;
            case RouteState.Starting: Render("busy", "State.Starting", Loc.Detail(s.Detail)); break;
            case RouteState.WaitingForDiscord: Render("busy", "State.Waiting", Loc.T("Detail.WaitingDiscord")); break;
            case RouteState.Error: Render("error", "State.Retrying", Loc.Detail(s.Detail)); break;
            case RouteState.Degraded: Render("error", "State.Degraded", Loc.Detail(s.Detail)); break;
            default: Render("off", "State.Off", Loc.T("Detail.ClickToRoute")); break;
        }

        var h = s.Last;
        if (s.State is RouteState.On or RouteState.Degraded && h is not null)
        {
            LatencyText.Text = h.PingMs is { } p ? $"{p:F0} ms" : h.TcpOk ? "-" : Loc.T("Stats.Fail");
            LossText.Text = $"{h.UdpLossPercent:F0} %";
            UsageText.Text = $"{h.EngineCpu:F1}% / {h.EngineMemMb:F0} MB";
            StatsCard.ToolTip = Loc.T("Stats.PingHint") + "\n" + (h.TcpOk ? Loc.T("Stats.ApiCheck", $"{h.TcpMs:F0}") : Loc.T("Stats.ApiCheck", Loc.T("Stats.Fail")));
        }
    }

    void Render(string visual, string stateKey, string detail)
    {
        if (_busy) visual = "busy";
        PowerButton.Tag = visual;
        var state = Loc.T(_busy ? (_busyKey is null ? "State.Working" : "State.SettingUp") : stateKey);
        StateText.Text = state;
        DetailText.Text = detail;
        if (visual != "on") { LatencyText.Text = LossText.Text = UsageText.Text = "-"; StatsCard.ToolTip = Loc.T("Stats.PingHint"); }
        _tray.Update(visual, state);
    }

    // ---------------- actions ----------------

    async void Power_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _forced = null;
        _busy = true;
        try
        {
            if (!PipeClient.ServiceInstalled())
            {
                _busyKey = "Detail.Installing";
                await RefreshAsync();
                var ok = await RunElevatedAsync("install" + (AppPaths.FindLocalEngineCache() is { } c ? $" --cache \"{c}\"" : ""));
                _busyKey = null;
                if (!ok)
                {
                    _busy = false;
                    _forced = ("error", "State.SetupFailed", Loc.T("Detail.SetupFailed", AppPaths.InstallLog));
                    await RefreshAsync();
                    return;
                }
                if (UserPrefs.LaunchAtSignIn) UserPrefs.LaunchAtSignIn = true; // re-point the Run entry at the installed exe
                ApplyFirstRunDefaults();
                await Task.Delay(1500);
                await PipeClient.SendAsync(new PipeRequest("enable"));
            }
            else
            {
                var on = _status?.State is RouteState.On or RouteState.Starting or RouteState.WaitingForDiscord or RouteState.Error or RouteState.Degraded;
                await PipeClient.SendAsync(new PipeRequest(on ? "disable" : "enable"), timeoutMs: 3000);
            }
        }
        finally { _busy = false; _busyKey = null; }
        await RefreshAsync();
    }

    static async Task<bool> RunElevatedAsync(string args)
    {
        try
        {
            var psi = new ProcessStartInfo(AppPaths.CurrentExe, args) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
            using var p = Process.Start(psi)!;
            await p.WaitForExitAsync();
            return p.ExitCode == 0;
        }
        catch (Win32Exception) { return false; } // UAC declined
    }

    void Settings_Click(object sender, RoutedEventArgs e) => _ = ShowSettingsAsync();

    async Task ShowSettingsAsync()
    {
        MainView.Visibility = Visibility.Collapsed;
        SettingsView.Visibility = Visibility.Visible;
        SettingsButton.Visibility = Visibility.Collapsed;
        BackButton.Visibility = Visibility.Visible;
        HeaderText.Text = Loc.T("Header.Settings");

        _loadingSettings = true;
        LaunchAtSignIn.IsChecked = UserPrefs.LaunchAtSignIn;
        CloseToTray.IsChecked = UserPrefs.CloseToTray;
        AutoUpdate.IsChecked = UserPrefs.CheckForUpdates;
        RenderUpdate();
        _settings = (await PipeClient.SendAsync(new PipeRequest("getSettings")))?.Settings;
        var svc = _settings is not null;
        TurnOnAtStartup.IsEnabled = ModeAuto.IsEnabled = ModeDpi.IsEnabled = ModeWg.IsEnabled = RouteVoice.IsEnabled = WgRow.IsEnabled = svc;
        var s = _settings ?? new RouteSettings();
        TurnOnAtStartup.IsChecked = s.TurnOnAtStartup;
        ModeAuto.IsChecked = s.Mode == "auto";
        ModeDpi.IsChecked = s.Mode == "dpi";
        ModeWg.IsChecked = s.Mode == "wireguard";
        RouteVoice.IsChecked = s.RouteVoiceUdp;
        RefreshWgText();
        _loadingSettings = false;
    }

    void RefreshWgText()
    {
        var path = _settings?.WireGuardConfPath;
        WgFileText.Text = string.IsNullOrEmpty(path) ? Loc.T("Settings.NoWg") : Path.GetFileName(path);
    }

    void Back_Click(object sender, RoutedEventArgs e)
    {
        SettingsView.Visibility = Visibility.Collapsed;
        MainView.Visibility = Visibility.Visible;
        BackButton.Visibility = Visibility.Collapsed;
        SettingsButton.Visibility = Visibility.Visible;
        HeaderText.Text = "DiscordRoute";
    }

    void Language_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || LanguageBox.SelectedItem is not ComboBoxItem { Tag: string lang }) return;
        UserPrefs.Language = lang;
        Loc.Set(lang);
    }

    // ---------------- updates ----------------

    void RenderUpdate()
    {
        var u = _updates;
        var v = u.Available?.Version.ToString(3);
        var offered = v is not null && u.State is UpdateService.Phase.Available or UpdateService.Phase.Downloading
                                                 or UpdateService.Phase.WaitingForApproval or UpdateService.Phase.Failed
                                                 or UpdateService.Phase.Checking or UpdateService.Phase.Idle;
        UpdateBanner.Visibility = offered ? Visibility.Visible : Visibility.Collapsed;
        UpdateText.Text = u.State switch
        {
            UpdateService.Phase.Downloading => Loc.T("Update.Downloading", $"{u.Progress * 100:F0}"),
            UpdateService.Phase.WaitingForApproval => Loc.T("Update.Approve"),
            UpdateService.Phase.Failed when v is not null => Loc.T("Update.Failed", u.Error ?? ""),
            _ when u.NoteKey is not null => Loc.T(u.NoteKey, v ?? ""),
            _ => Loc.T("Update.Available", v ?? ""),
        };
        UpdateButton.Visibility = u.State is UpdateService.Phase.Available or UpdateService.Phase.Failed ? Visibility.Visible : Visibility.Collapsed;
        UpdateButton.Content = Loc.T(u.State == UpdateService.Phase.Failed ? "Update.Retry" : "Update.Install");
        _tray.SetUpdate(u.State == UpdateService.Phase.Available ? v : null);

        VersionText.Text = Loc.T("Settings.Version", UpdateService.Current.ToString(3)) + u.State switch
        {
            UpdateService.Phase.Checking => "  ·  " + Loc.T("Update.Checking"),
            UpdateService.Phase.UpToDate => "  ·  " + Loc.T("Update.UpToDate"),
            UpdateService.Phase.Available or UpdateService.Phase.Downloading or UpdateService.Phase.WaitingForApproval => "  ·  " + Loc.T("Update.AvailableShort", v ?? ""),
            UpdateService.Phase.Failed when v is null => "\n" + Loc.T("Update.CheckFailed", u.Error ?? ""),
            _ => "",
        };
        CheckNowButton.IsEnabled = u.State is not (UpdateService.Phase.Checking or UpdateService.Phase.Downloading or UpdateService.Phase.WaitingForApproval);

        // One tray notification per version.
        if (!u.Quiet && u.State == UpdateService.Phase.Available && v is not null && UserPrefs.NotifiedVersion != v)
        {
            UserPrefs.NotifiedVersion = v;
            _tray.Notify(Loc.T("Update.BalloonTitle", v), Loc.T("Update.BalloonBody"));
        }
    }

    async void Update_Click(object sender, RoutedEventArgs e)
    {
        if (_updates.Available is not { } u) return;
        if (!PipeClient.ServiceInstalled())
        {
            // Not installed yet: nothing to upgrade, just open the release page.
            Process.Start(new ProcessStartInfo(u.Page.ToString()) { UseShellExecute = true });
            return;
        }
        await _updates.InstallAsync();
    }

    async void CheckNow_Click(object sender, RoutedEventArgs e) => await _updates.CheckAsync(manual: true);

    void AutoUpdate_Click(object sender, RoutedEventArgs e) => UserPrefs.CheckForUpdates = AutoUpdate.IsChecked == true;

    /// <summary>Preview aid: show the banner for a pretend release.</summary>
    internal void ShowUpdateForPreview(Version v) => _updates.ShowForPreview(v);

    RouteStatus? _previewStatus; // render-preview only: a service status to show instead of the real one
    internal async void ShowStatusForPreview(RouteStatus? s) { _previewStatus = s; await RefreshAsync(); }

    void LaunchAtSignIn_Click(object sender, RoutedEventArgs e) => UserPrefs.LaunchAtSignIn = LaunchAtSignIn.IsChecked == true;
    void CloseToTray_Click(object sender, RoutedEventArgs e) => UserPrefs.CloseToTray = CloseToTray.IsChecked == true;

    async void ServiceSetting_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings || _settings is null) return;
        _settings.TurnOnAtStartup = TurnOnAtStartup.IsChecked == true;
        _settings.Mode = ModeWg.IsChecked == true ? "wireguard" : ModeDpi.IsChecked == true ? "dpi" : "auto";
        _settings.RouteVoiceUdp = RouteVoice.IsChecked == true;
        await PipeClient.SendAsync(new PipeRequest("setSettings", _settings), timeoutMs: 3000);
    }

    async void ChooseWg_Click(object sender, RoutedEventArgs e)
    {
        if (_settings is null) return;
        var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "WireGuard (*.conf)|*.conf", Title = Loc.T("Settings.ChooseWgTitle") };
        if (dlg.ShowDialog(this) != true) return;
        try { Core.WireGuard.WireGuardConfig.Parse(await File.ReadAllTextAsync(dlg.FileName)); }
        catch (FormatException ex) { WgFileText.Text = Loc.T("Settings.InvalidProfile") + ex.Message; return; }
        // The service (LocalSystem) reads the profile from this path when it starts the tunnel.
        _settings.WireGuardConfPath = dlg.FileName;
        RefreshWgText();
        await PipeClient.SendAsync(new PipeRequest("setSettings", _settings), timeoutMs: 3000);
    }

    void NetworkCheck_Click(object sender, RoutedEventArgs e)
    {
        var s = _status;
        var summary = s is null ? null
            : $"{s.State}, {s.Mode ?? "-"}, {s.Detail}" + (s.Last?.PingMs is { } p ? $", ping {p:F0} ms" : "") + $", Discord processes {s.DiscordProcesses}";
        new ReportWindow(this, summary).Show();
    }

    void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        var dir = Directory.Exists(AppPaths.DataDir) ? AppPaths.DataDir : AppContext.BaseDirectory;
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
    }

    async void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        var r = MessageBox.Show(this, Loc.T("Uninstall.Body"), Loc.T("Uninstall.Title"), MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (r != MessageBoxResult.OK) return;
        _busy = true;
        var ok = await RunElevatedAsync("uninstall");
        _busy = false;
        UserPrefs.LaunchAtSignIn = false;
        if (ok) ExitApp(); else await RefreshAsync();
    }

    // ---------------- window / tray ----------------

    public void ShowFromTray()
    {
        ShowInTaskbar = true;
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_exiting && UserPrefs.CloseToTray)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
        ExitApp();
    }

    void ExitApp()
    {
        if (_exiting) return;
        _exiting = true;
        _timer.Stop();
        _tray.Dispose();
        Application.Current.Shutdown();
    }

    void DarkTitleBar()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        int on = 1;
        DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int)); // DWMWA_USE_IMMERSIVE_DARK_MODE
        int color = 0x0014100E;                                // COLORREF 0x00BBGGRR = #0E1014 (window background)
        DwmSetWindowAttribute(hwnd, 35, ref color, sizeof(int)); // DWMWA_CAPTION_COLOR (Windows 11)
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
}
