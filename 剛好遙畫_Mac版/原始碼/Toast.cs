using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace RemoteControl;

/// <summary>在螢幕右上角短暫顯示的提示,不會搶走焦點。</summary>
static class Toast
{
    static Window? _current;

    public static void Show(string text)
    {
        _current?.Close();
        var window = _current = new Window
        {
            Title = "剛好遙畫 提示",
            SystemDecorations = SystemDecorations.None,
            TransparencyLevelHint = [WindowTransparencyLevel.Transparent],
            Background = Brushes.Transparent,
            SizeToContent = SizeToContent.WidthAndHeight,
            CanResize = false,
            Topmost = true,
            ShowActivated = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Content = new Border
            {
                Background = Brush.Parse("#F7FFFFFF"),
                BorderBrush = Brush.Parse("#E6CCE0"),
                BorderThickness = new(1.2),
                CornerRadius = new(14),
                Padding = new(18, 12),
                Child = new TextBlock { Text = text },
            },
        };
        window.SizeChanged += (_, e) =>
        {
            if (window.Screens.Primary is not { } screen) return;
            var area = screen.WorkingArea;
            window.Position = new PixelPoint(
                area.Right - (int)((e.NewSize.Width + 16) * window.DesktopScaling),
                area.Y + (int)(12 * window.DesktopScaling));
        };
        window.Show();
        DispatcherTimer.RunOnce(window.Close, TimeSpan.FromSeconds(3));
    }
}
