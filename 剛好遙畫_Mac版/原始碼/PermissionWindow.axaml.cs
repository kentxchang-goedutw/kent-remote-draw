using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;

namespace RemoteControl;

/// <summary>顯示兩個 Mac 權限的狀態,並帶使用者到系統設定。</summary>
sealed partial class PermissionWindow : Window
{
    static readonly IBrush Allowed = Brush.Parse("#1E6B58"), Missing = Brush.Parse("#C23461");
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };

    public PermissionWindow() : this(() => { }) { }

    public PermissionWindow(Action relaunch)
    {
        InitializeComponent();
        AskCapture.Click += (_, _) => Mac.AskCapture();
        AskControl.Click += (_, _) => Mac.AskControl();
        Relaunch.Click += (_, _) => relaunch();
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape || (e.Key == Key.W && e.KeyModifiers == KeyModifiers.Meta)) Close();
        };
        _timer.Tick += (_, _) => Refresh();
        Closed += (_, _) => _timer.Stop();
        Refresh();
        _timer.Start();
    }

    void Refresh()
    {
        Show(CaptureState, CaptureButtons, Mac.CanCapture);
        Show(ControlState, ControlButtons, Mac.CanControl);
    }

    static void Show(TextBlock state, Control buttons, bool allowed)
    {
        state.Text = allowed ? "✓ 已允許" : "尚未允許";
        state.Foreground = allowed ? Allowed : Missing;
        buttons.IsVisible = !allowed;
    }
}
