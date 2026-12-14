using System.Windows;

namespace DiscordRoute.App;

/// <summary>
/// The UI must never vanish silently: unexpected exceptions are written to
/// %LOCALAPPDATA%\DiscordRoute\ui.log and, on the UI thread, swallowed so the window and tray stay up.
/// Routing is unaffected either way: the service owns it.
/// </summary>
static class CrashLog
{
    public static string LogFile =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DiscordRoute", "ui.log");

    public static void Hook(Application app)
    {
        app.DispatcherUnhandledException += (_, e) => { Write("UI thread", e.Exception); e.Handled = true; };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Write("fatal", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => { Write("background task", e.Exception); e.SetObserved(); };
    }

    public static void Write(string where, Exception? ex)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogFile)!);
            var fi = new FileInfo(LogFile);
            if (fi.Exists && fi.Length > 1024 * 1024) fi.Delete();
            File.AppendAllText(LogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{where}] {ex}{Environment.NewLine}");
        }
        catch { /* logging must never throw */ }
    }
}
