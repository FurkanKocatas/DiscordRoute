using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DiscordRoute.Core.Diagnostics;

namespace DiscordRoute.App;

/// <summary>Runs the network check and shows the report with a Copy button (built in code: one small dialog).</summary>
sealed class ReportWindow : Window
{
    readonly TextBox _text;
    readonly Button _copy;

    public ReportWindow(Window owner, string? serviceSummary)
    {
        Owner = owner;
        Title = Loc.T("Diag.Title");
        Width = 620; Height = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(0x0E, 0x10, 0x14));
        Icon = owner.Icon;

        _text = new TextBox
        {
            IsReadOnly = true,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 12,
            Background = new SolidColorBrush(Color.FromRgb(0x17, 0x1A, 0x21)),
            Foreground = new SolidColorBrush(Color.FromRgb(0xE8, 0xEA, 0xF0)),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(12),
            TextWrapping = TextWrapping.NoWrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Text = Loc.T("Diag.Running"),
        };
        _copy = new Button { Content = Loc.T("Diag.Copy"), Padding = new Thickness(16, 6, 16, 6), Margin = new Thickness(0, 12, 0, 0), HorizontalAlignment = HorizontalAlignment.Right, IsEnabled = false };
        _copy.Click += (_, _) => { Clipboard.SetText(_text.Text); _copy.Content = Loc.T("Diag.Copied"); };

        var grid = new Grid { Margin = new Thickness(16) };
        grid.RowDefinitions.Add(new RowDefinition());
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.Children.Add(_text);
        Grid.SetRow(_copy, 1);
        grid.Children.Add(_copy);
        Content = grid;

        Loaded += async (_, _) =>
        {
            var version = typeof(ReportWindow).Assembly.GetName().Version?.ToString(3) ?? "?";
            try
            {
                _text.Text = await NetworkReport.RunAsync(version, serviceSummary,
                    step => Dispatcher.Invoke(() => _text.Text = Loc.T("Diag.Running") + "  " + step), CancellationToken.None);
            }
            catch (Exception e) { _text.Text = "Network check failed: " + e.Message; }
            _copy.IsEnabled = true;
        };
    }
}
