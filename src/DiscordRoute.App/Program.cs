using System.ServiceProcess;
using System.Threading;

namespace DiscordRoute.App;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        var verb = args.Length > 0 ? args[0].TrimStart('-', '/').ToLowerInvariant() : "";
        switch (verb)
        {
            case "service":
                ServiceBase.Run(new RouteWindowsService());
                return 0;
            case "install":
                return Installer.Install(args);
            case "uninstall":
                return Installer.Uninstall(args);
            case "render-preview":
                Loc.Set(args.Length > 2 ? args[2] : "en");
                return Preview.Render(args.Length > 1 ? args[1] : ".");
        }

        Loc.Set(UserPrefs.Language ?? Loc.DefaultLanguage());
        if (Updater.HandOffOrUpgrade(args)) return 0;

        // UI: single instance. A second launch just brings the first window forward.
        using var mutex = new Mutex(true, @"Local\DiscordRoute.UI", out bool first);
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\DiscordRoute.UI.Show");
        if (!first)
        {
            show.Set();
            return 0;
        }

        var app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
        CrashLog.Hook(app);
        var window = new MainWindow(startHidden: args.Contains("--tray"));
        new Thread(() =>
        {
            while (show.WaitOne())
                app.Dispatcher.Invoke(window.ShowFromTray);
        }) { IsBackground = true }.Start();
        return app.Run(window);
    }
}
