using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DiscordRoute.Core.Health;
using DiscordRoute.Core.Runtime;

namespace DiscordRoute.App;

/// <summary>Dev aid: renders the main and settings screens to PNG (DiscordRoute.exe render-preview &lt;dir&gt;).</summary>
static class Preview
{
    public static int Render(string dir)
    {
        Directory.CreateDirectory(dir);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var w = new MainWindow(startHidden: false) { Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false };
        w.Show();
        var step = 0;
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        t.Tick += (_, _) =>
        {
            switch (step++)
            {
                case 0:
                    Save(w, Path.Combine(dir, "main.png"));
                    // On, but the API check has failed three times in a row (direct ping still answers).
                    w.ShowStatusForPreview(new RouteStatus(RouteState.Degraded, "Dpi", "Discord is not reachable through the bypass right now",
                        new HealthSample(DateTimeOffset.Now, false, null, "reset", 5, 0, 24, 0, 0, 3, 0.1, 61, PingMs: 24), 6, false));
                    step = 10;
                    break;
                case 11:
                    Save(w, Path.Combine(dir, "main-degraded.png"));
                    w.ShowStatusForPreview(null);
                    w.ShowUpdateForPreview(new Version(9, 9, 9));
                    step = 1;
                    break;
                case 1:
                    Save(w, Path.Combine(dir, "main-update.png"));
                    Invoke(w, "Settings_Click");
                    break;
                case 2:
                    Save(w, Path.Combine(dir, "settings.png"));
                    // Same path as a user click on the language dropdown: toggle its button through UI
                    // Automation (this is what crashed with invariant globalization), then pick the other language.
                    var box = (System.Windows.Controls.ComboBox)w.FindName("LanguageBox");
                    var toggle = FindChild<System.Windows.Controls.Primitives.ToggleButton>(box)!;
                    ((System.Windows.Automation.Provider.IToggleProvider)new System.Windows.Automation.Peers.ToggleButtonAutomationPeer(toggle)).Toggle();
                    break;
                case 3:
                    Save(w, Path.Combine(dir, "dropdown-open.png"));
                    var lb = (System.Windows.Controls.ComboBox)w.FindName("LanguageBox");
                    lb.SelectedIndex = lb.SelectedIndex == 0 ? 1 : 0;
                    lb.IsDropDownOpen = false;
                    break;
                case 4:
                    Save(w, Path.Combine(dir, "settings-switched.png"));
                    Invoke(w, "Back_Click");
                    break;
                case 5:
                    Save(w, Path.Combine(dir, "main-update-switched.png"));
                    t.Stop(); w.DisposeTray(); app.Shutdown(); Environment.Exit(0);
                    break;
            }
        };
        t.Start();
        return app.Run();
    }

    static void Invoke(MainWindow w, string handler) =>
        typeof(MainWindow).GetMethod(handler, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(w, [w, new RoutedEventArgs()]);

    static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var c = VisualTreeHelper.GetChild(parent, i);
            if (c is T t) return t;
            if (FindChild<T>(c) is { } found) return found;
        }
        return null;
    }

    static void Save(Window w, string file)
    {
        var root = (FrameworkElement)w.Content;
        var dpi = VisualTreeHelper.GetDpi(w);
        var rtb = new RenderTargetBitmap((int)(w.ActualWidth * dpi.DpiScaleX), (int)(w.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(w.Background, null, new Rect(0, 0, w.ActualWidth, w.ActualHeight));
            dc.DrawRectangle(new VisualBrush(root), null, new Rect(root.TranslatePoint(new Point(), w), new Size(root.ActualWidth, root.ActualHeight)));
        }
        rtb.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(file);
        enc.Save(fs);
    }
}
