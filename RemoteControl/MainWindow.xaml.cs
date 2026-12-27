using System.ComponentModel;
using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using QRCoder;
using Forms = System.Windows.Forms;
using Gdi = System.Drawing;

namespace RemoteControl;

public partial class MainWindow : Window
{
    const string AppTitle = "剛好遙畫";
    static readonly Color StoppedColor = Color.FromRgb(0xA7, 0x99, 0xB3);
    static readonly Color WaitingColor = Color.FromRgb(0x4C, 0xC9, 0xA7);
    static readonly Color ConnectedColor = Color.FromRgb(0xFF, 0x7B, 0x9C);

    readonly Settings _settings = Settings.Load();
    readonly AnnotationManager _annotations = new();
    readonly MediaManager _media = new();
    AnnotationOverlay? _overlay;
    MediaOverlay? _mediaOverlay;
    readonly WebServer _server;
    readonly Forms.NotifyIcon _tray = new();
    readonly Forms.ToolStripMenuItem _trayDisconnect = new("中斷連線");
    readonly Forms.ToolStripMenuItem _trayClearAnnotations = new("清除螢幕畫記") { Enabled = false };
    readonly Forms.ToolStripMenuItem _trayCloseMedia = new("結束畫面投影") { Enabled = false };
    readonly Dictionary<Color, Gdi.Icon> _trayIcons = new[] { StoppedColor, WaitingColor, ConnectedColor }
        .ToDictionary(color => color, DrawTrayIcon);
    bool _running, _exiting, _trayTipShown;

    public MainWindow()
    {
        InitializeComponent();

        // 剪貼簿只能在介面執行緒存取
        _server = new WebServer(_settings,
            () => Dispatcher.Invoke(() => Forms.Clipboard.GetText()),
            text => Dispatcher.Invoke(() => Forms.Clipboard.SetDataObject(text, true, 5, 100)),
            _annotations,
            _media);
        _server.ClientChanged += ip => Dispatcher.BeginInvoke(() => ShowClient(ip));
        _annotations.Changed += () => Dispatcher.BeginInvoke(RefreshAnnotations);
        _media.FrameChanged += frame => Dispatcher.BeginInvoke(() => RefreshMedia(frame));

        Port.Text = _settings.Port.ToString();
        PreventSleep.IsChecked = _settings.PreventSleep;
        UseHttps.IsChecked = _settings.UseHttps;

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("顯示視窗", null, (_, _) => ShowWindow());
        menu.Items.Add(_trayCloseMedia);
        menu.Items.Add(_trayClearAnnotations);
        menu.Items.Add(_trayDisconnect);
        menu.Items.Add("結束程式", null, (_, _) => { _exiting = true; Close(); });
        _trayDisconnect.Click += async (_, _) => await _server.DisconnectAsync();
        _trayClearAnnotations.Click += (_, _) => _annotations.Clear(notifyClients: true);
        _trayCloseMedia.Click += (_, _) => _media.Close(notifyClient: true);
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => ShowWindow();

        ShowStatus("服務未啟動", StoppedColor);
        UpdateControls();
        _tray.Visible = true;

        Halo.BeginAnimation(OpacityProperty, new DoubleAnimation(.45, .1, TimeSpan.FromSeconds(1.4))
        {
            AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever,
        });

        Application.Current.SessionEnding += (_, _) => _exiting = true;
        Loaded += async (_, _) => { if (_settings.PasswordHash != null) await StartServerAsync(); else Password.Focus(); };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        int round = 2; // Windows 11 圓角視窗
        DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 33, ref round, sizeof(int));
    }

    // ---------- 服務 ----------

    async Task StartServerAsync()
    {
        if (_settings.PasswordHash == null)
        {
            Message.Text = "請先設定密碼。";
            Password.Focus();
            return;
        }
        if (!TryReadPort(out int port)) return;

        Toggle.IsEnabled = UseHttps.IsEnabled = false;
        Message.Text = "";
        _settings.Port = port;
        _settings.Save();
        try
        {
            await Task.Run(_server.StartAsync);
            _running = true;
            string scheme = _settings.UseHttps ? "https" : "http";
            foreach (var address in WebServer.GetLanAddresses()) Urls.Items.Add($"{scheme}://{address}:{port}");
            Urls.SelectedIndex = 0;
            ShowClient(null);
        }
        catch (Exception e)
        {
            Message.Text = "無法啟動服務,連接埠可能已被占用。" + e.Message;
        }
        UpdateSleep();
        UpdateControls();
    }

    async Task StopServerAsync()
    {
        Toggle.IsEnabled = UseHttps.IsEnabled = false;
        _annotations.Clear();
        _media.Close();
        _overlay?.Close();
        _overlay = null;
        _mediaOverlay?.Close();
        _mediaOverlay = null;
        await Task.Run(_server.StopAsync);
        _running = false;
        Urls.Items.Clear();
        ShowStatus("服務未啟動", StoppedColor);
        UpdateSleep();
        UpdateControls();
    }

    bool TryReadPort(out int port)
    {
        bool valid = int.TryParse(Port.Text, out port) && port is >= 1024 and <= 65535;
        if (!valid) Message.Text = "連接埠必須是 1024 到 65535 的數字。";
        return valid;
    }

    async void Toggle_Click(object sender, RoutedEventArgs e)
    {
        if (_running) await StopServerAsync(); else await StartServerAsync();
    }

    async void Disconnect_Click(object sender, RoutedEventArgs e) => await _server.DisconnectAsync();

    void ClearAnnotations_Click(object sender, RoutedEventArgs e) => _annotations.Clear(notifyClients: true);

    void RefreshAnnotations()
    {
        var items = _annotations.GetRenderCopy();
        bool has = items.Count > 0;
        if (has && _overlay == null) _overlay = new AnnotationOverlay();
        _overlay?.UpdateItems(items);
        ClearAnnotations.IsEnabled = _trayClearAnnotations.Enabled = has;
        ClearAnnotations.ToolTip = has ? $"清除目前螢幕上的 {items.Count} 筆畫記" : "目前沒有畫記";
    }

    void RefreshMedia(byte[]? frame)
    {
        if (frame == null)
        {
            _mediaOverlay?.HideProjection();
            _trayCloseMedia.Enabled = false;
            return;
        }
        if (_mediaOverlay == null)
        {
            _mediaOverlay = new MediaOverlay();
            _mediaOverlay.EscapePressed += () => _media.Close(notifyClient: true);
        }
        _mediaOverlay.ShowFrame(frame);
        _trayCloseMedia.Enabled = true;
        if (_annotations.HasAnnotations) RefreshAnnotations();
    }

    async void SetPassword_Click(object sender, RoutedEventArgs e) => await SavePasswordAsync();

    async void Password_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) await SavePasswordAsync();
    }

    async Task SavePasswordAsync()
    {
        if (Password.Password.Length == 0)
        {
            Message.Text = "請輸入密碼。";
            return;
        }
        _settings.SetPassword(Password.Password);
        _settings.Save();
        Password.Clear();
        await _server.DisconnectAsync(); // 舊密碼的登入全部失效
        if (_running) UpdateControls(); else await StartServerAsync();
        if (_running) Message.Text = "密碼已儲存。";
    }

    /// <summary>加入只允許區域子網路連入的防火牆規則,需要系統管理員同意。</summary>
    async void Firewall_Click(object sender, RoutedEventArgs e)
    {
        if (!TryReadPort(out int port)) return;
        // 先刪除 Windows 詢問視窗按「取消」時留下的封鎖規則,否則允許規則無效
        string command =
            $"netsh advfirewall firewall delete rule name=all program=\"{Environment.ProcessPath}\" & " +
            "netsh advfirewall firewall delete rule name=LanRemoteControl & " +
            "netsh advfirewall firewall add rule name=LanRemoteControl dir=in action=allow protocol=TCP " +
            $"localport={port} remoteip=localsubnet";
        try
        {
            using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/s /c \"{command}\"")
            {
                UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
            })!;
            await process.WaitForExitAsync();
            Message.Text = process.ExitCode == 0 ? "防火牆已允許區網連線。" : "防火牆設定失敗。";
        }
        catch (Win32Exception) { } // 使用者在 UAC 視窗按了「否」
    }

    void PreventSleep_Click(object sender, RoutedEventArgs e)
    {
        _settings.PreventSleep = PreventSleep.IsChecked == true;
        _settings.Save();
        UpdateSleep();
    }

    async void UseHttps_Click(object sender, RoutedEventArgs e)
    {
        _settings.UseHttps = UseHttps.IsChecked == true;
        _settings.Save();
        if (_running)
        {
            await StopServerAsync();
            await StartServerAsync();
            if (_running) Message.Text = _settings.UseHttps ? "已切換為 HTTPS 加密連線，請重新掃描 QR Code。" : "已切換為 HTTP 直接連線，請重新掃描 QR Code。";
        }
    }

    void UpdateSleep()
    {
        const uint continuous = 0x80000000, systemRequired = 0x00000001;
        SetThreadExecutionState(_running && _settings.PreventSleep ? continuous | systemRequired : continuous);
    }

    // ---------- 畫面 ----------

    void ShowClient(string? ip)
    {
        if (!_running) return;
        Disconnect.IsEnabled = _trayDisconnect.Enabled = ip != null;
        if (ip == null)
        {
            ShowStatus("等待連線", WaitingColor);
            return;
        }
        ShowStatus("連線中 " + ip, ConnectedColor);
        _tray.ShowBalloonTip(3000, AppTitle, ip + " 已連線,正在操作這台電腦", Forms.ToolTipIcon.Info);
    }

    void ShowStatus(string text, Color color)
    {
        Status.Text = text;
        Dot.Fill = new SolidColorBrush(color);
        _tray.Text = AppTitle + " - " + text;
        _tray.Icon = _trayIcons[color];
    }

    void UpdateControls()
    {
        Toggle.Content = _running ? "停止服務" : "啟動服務";
        Toggle.IsEnabled = UseHttps.IsEnabled = true;
        Port.IsEnabled = !_running;
        CopyUrl.IsEnabled = Urls.IsEnabled = _running;
        if (!_running) Disconnect.IsEnabled = _trayDisconnect.Enabled = false;
        PasswordLabel.Text = _settings.PasswordHash != null ? "連線密碼(已設定,輸入新密碼可更換)" : "連線密碼(第一次使用請先設定)";
    }

    void Urls_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        QrHint.Visibility = Urls.SelectedItem == null ? Visibility.Visible : Visibility.Collapsed;
        if (Urls.SelectedItem is not string url)
        {
            Qr.Source = null;
            return;
        }
        using var data = QRCodeGenerator.GenerateQrCode(url, QRCodeGenerator.ECCLevel.M);
        using var stream = new MemoryStream(new PngByteQRCode(data).GetGraphic(10, [0x43, 0x32, 0x42], [255, 255, 255], drawQuietZones: false));
        Qr.Source = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
    }

    void CopyUrl_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Forms.Clipboard.SetDataObject((string)Urls.SelectedItem, true, 5, 100);
            Message.Text = "網址已複製。";
        }
        catch (ExternalException) { Message.Text = "剪貼簿被其他程式占用,請再試一次。"; }
    }

    void Link_RequestNavigate(object sender, RequestNavigateEventArgs e) =>
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });

    void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    void Close_Click(object sender, RoutedEventArgs e) => Close();

    void ShowWindow()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!_exiting)
        {
            e.Cancel = true;
            Hide();
            if (!_trayTipShown) _tray.ShowBalloonTip(3000, AppTitle, "程式仍在執行,可從這裡再次開啟或結束。", Forms.ToolTipIcon.Info);
            _trayTipShown = true;
        }
        else if (_running)
        {
            // 先停止服務(放開按住的按鍵)再真正關閉
            e.Cancel = true;
            await StopServerAsync();
            Close();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _overlay?.Close();
        _overlay = null;
        _mediaOverlay?.Close();
        _mediaOverlay = null;
        _tray.Dispose();
        base.OnClosed(e);
    }

    /// <summary>程式圖示右下角加上代表狀態的色點。</summary>
    static Gdi.Icon DrawTrayIcon(Color color)
    {
        using var source = Application.GetResourceStream(new Uri("icon.png", UriKind.Relative)).Stream;
        using var logo = new Gdi.Bitmap(source);
        using var bitmap = new Gdi.Bitmap(32, 32);
        using (var g = Gdi.Graphics.FromImage(bitmap))
        using (var brush = new Gdi.SolidBrush(Gdi.Color.FromArgb(color.R, color.G, color.B)))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(logo, 0, 0, 32, 32);
            g.FillEllipse(Gdi.Brushes.White, 17, 17, 15, 15);
            g.FillEllipse(brush, 19, 19, 11, 11);
        }
        return Gdi.Icon.FromHandle(bitmap.GetHicon());
    }

    [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint flags);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
}
