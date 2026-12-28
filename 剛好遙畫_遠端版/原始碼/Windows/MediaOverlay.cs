using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace RemoteControl;

/// <summary>全螢幕置頂的 PC 鏡頭／圖片即時投影視窗（與平板端顯示完全一致）。</summary>
sealed class MediaOverlay : Window
{
    readonly Image _image = new()
    {
        Stretch = Stretch.Uniform,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
    };
    nint _hwnd;

    /// <summary>PC 端按下 Esc 鍵結束投影時觸發。</summary>
    public event Action? EscapePressed;

    public MediaOverlay()
    {
        Title = "剛好遙畫 即時投影";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Background = new SolidColorBrush(Color.FromRgb(0x14, 0x11, 0x18));
        Left = 0;
        Top = 0;
        Width = SystemParameters.PrimaryScreenWidth;
        Height = SystemParameters.PrimaryScreenHeight;

        RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.HighQuality);
        Content = _image;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        nint style = GetWindowLongPtr(_hwnd, GWL_EXSTYLE);
        style |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
        SetWindowLongPtr(_hwnd, GWL_EXSTYLE, style);
        HwndSource.FromHwnd(_hwnd)!.AddHook(OnMessage);
        SyncBounds();
    }

    nint OnMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == WM_HOTKEY) EscapePressed?.Invoke();
        return 0;
    }

    public void ShowFrame(byte[] jpegBytes)
    {
        try
        {
            using var ms = new MemoryStream(jpegBytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();

            _image.Source = bmp;
            if (!IsVisible)
            {
                Show();
                // 視窗不會取得焦點,所以投影期間用系統快速鍵接收 Esc
                RegisterHotKey(_hwnd, 1, 0, VK_ESCAPE);
            }
            SyncBounds();
        }
        catch
        {
            // 忽略損壞或不完整的單張影格
        }
    }

    public void HideProjection()
    {
        _image.Source = null;
        if (!IsVisible) return;
        UnregisterHotKey(_hwnd, 1);
        Hide();
    }

    void SyncBounds()
    {
        int physW = GetSystemMetrics(0);
        int physH = GetSystemMetrics(1);
        if (_hwnd != 0 && physW > 0 && physH > 0)
        {
            SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, physW, physH,
                SWP_NOACTIVATE | SWP_NOOWNERZORDER);
        }
        else
        {
            Left = 0;
            Top = 0;
            Width = SystemParameters.PrimaryScreenWidth;
            Height = SystemParameters.PrimaryScreenHeight;
        }
    }

    const int WM_HOTKEY = 0x0312;
    const uint VK_ESCAPE = 0x1B;
    const int GWL_EXSTYLE = -20;
    const int WS_EX_TOOLWINDOW = 0x00000080;
    const int WS_EX_NOACTIVATE = 0x08000000;
    static readonly nint HWND_TOPMOST = -1;
    const uint SWP_NOACTIVATE = 0x0010;
    const uint SWP_NOOWNERZORDER = 0x0200;

    [DllImport("user32.dll")] static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(nint hwnd, int id);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")] static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")] static extern nint SetWindowLongPtr(nint hwnd, int index, nint newLong);
}
