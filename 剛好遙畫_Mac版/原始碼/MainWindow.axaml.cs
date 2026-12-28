using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using QRCoder;
using SkiaSharp;

namespace RemoteControl;

sealed partial class MainWindow : Window
{
    const string AppTitle = "剛好遙畫";
    static readonly Color StoppedColor = Color.Parse("#A799B3");
    static readonly Color WaitingColor = Color.Parse("#4CC9A7");
    static readonly Color ConnectedColor = Color.Parse("#FF7B9C");

    readonly Settings _settings = Settings.Load();
    readonly AnnotationManager _annotations = new();
    readonly MediaManager _media = new();
    readonly WebServer _server;
    AnnotationOverlay? _overlay;
    MediaOverlay? _mediaOverlay;
    PermissionWindow? _permissions;
    readonly TrayIcon _tray = new();
    readonly NativeMenuItem _trayDisconnect = new("中斷連線") { IsEnabled = false };
    readonly NativeMenuItem _trayClearAnnotations = new("清除螢幕畫記") { IsEnabled = false };
    readonly NativeMenuItem _trayCloseMedia = new("結束畫面投影") { IsEnabled = false };
    readonly Dictionary<Color, WindowIcon> _trayIcons = new[] { StoppedColor, WaitingColor, ConnectedColor }
        .ToDictionary(color => color, DrawTrayIcon);
    bool _running, _connected, _exiting, _closeTipShown;

    public MainWindow()
    {
        InitializeComponent();
        using (var icon = Resource("icon.png")) Logo.Source = new Bitmap(icon);

        // 剪貼簿只在介面執行緒存取
        _server = new WebServer(_settings,
            () => Dispatcher.UIThread.Invoke(Mac.GetClipboard),
            text => Dispatcher.UIThread.Invoke(() => Mac.SetClipboard(text)),
            _annotations,
            _media);
        _server.ClientChanged += ip => Dispatcher.UIThread.Post(() => ShowClient(ip));
        _annotations.Changed += () => Dispatcher.UIThread.Post(RefreshAnnotations);
        _media.FrameChanged += frame => Dispatcher.UIThread.Post(() => RefreshMedia(frame));

        Port.Text = _settings.Port.ToString();
        PreventSleep.IsChecked = _settings.PreventSleep;
        UseHttps.IsChecked = _settings.UseHttps;

        var show = new NativeMenuItem("顯示視窗");
        var quit = new NativeMenuItem("結束程式");
        show.Click += (_, _) => ShowWindow();
        quit.Click += (_, _) => Quit();
        _trayDisconnect.Click += async (_, _) => await _server.DisconnectAsync();
        _trayClearAnnotations.Click += (_, _) => _annotations.Clear(notifyClients: true);
        _trayCloseMedia.Click += (_, _) => _media.Close(notifyClient: true);
        _tray.Menu = new NativeMenu { show, _trayCloseMedia, _trayClearAnnotations, _trayDisconnect, new NativeMenuItemSeparator(), quit };
        TrayIcon.SetIcons(Application.Current!, [_tray]);

        ShowStatus("服務未啟動", StoppedColor);
        UpdateControls();

        TitleBar.PointerPressed += (_, e) => { if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e); };
        KeyDown += (_, e) => { if (e.Key == Key.W && e.KeyModifiers == KeyModifiers.Meta) Close(); };
        Loaded += OnFirstLoaded;
    }

    static Stream Resource(string name) => typeof(MainWindow).Assembly.GetManifestResourceStream(name)!;

    async void OnFirstLoaded(object? sender, RoutedEventArgs e)
    {
        Loaded -= OnFirstLoaded;
        if (_settings.PasswordHash != null) await StartServerAsync(); else Password.Focus();
        if (!Mac.CanCapture) ShowPermissions();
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
        if (!int.TryParse(Port.Text, out int port) || port is < 1024 or > 65535)
        {
            Message.Text = "連接埠必須是 1024 到 65535 的數字。";
            return;
        }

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
            if (Urls.Items.Count == 0) Message.Text = "找不到區域網路,請先連上 Wi-Fi 或網路線,再重新啟動服務。";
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
        CloseOverlays();
        await Task.Run(_server.StopAsync);
        _running = _connected = false;
        Urls.Items.Clear();
        ShowStatus("服務未啟動", StoppedColor);
        UpdateSleep();
        UpdateControls();
    }

    void CloseOverlays()
    {
        _overlay?.Dispose();
        _overlay = null;
        _mediaOverlay?.Dispose();
        _mediaOverlay = null;
    }

    async void Toggle_Click(object? sender, RoutedEventArgs e)
    {
        if (_running) await StopServerAsync(); else await StartServerAsync();
    }

    async void Disconnect_Click(object? sender, RoutedEventArgs e) => await _server.DisconnectAsync();

    void ClearAnnotations_Click(object? sender, RoutedEventArgs e) => _annotations.Clear(notifyClients: true);

    void RefreshAnnotations()
    {
        var items = _annotations.GetRenderCopy();
        bool has = items.Count > 0;
        if (has) _overlay ??= new AnnotationOverlay();
        _overlay?.UpdateItems(items);
        ClearAnnotations.IsEnabled = _trayClearAnnotations.IsEnabled = has;
        ToolTip.SetTip(ClearAnnotations, has ? $"清除目前螢幕上的 {items.Count} 筆畫記" : "目前沒有畫記");
    }

    void RefreshMedia(byte[]? frame)
    {
        // 結束投影後,可能還有較早的影格排在後面
        if (frame == null || !_media.IsActive)
        {
            _mediaOverlay?.HideProjection();
            _trayCloseMedia.IsEnabled = false;
            return;
        }
        _mediaOverlay ??= new MediaOverlay(() => _media.Close(notifyClient: true));
        _mediaOverlay.ShowFrame(frame);
        _trayCloseMedia.IsEnabled = true;
    }

    async void SetPassword_Click(object? sender, RoutedEventArgs e) => await SavePasswordAsync();

    async void Password_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) await SavePasswordAsync();
    }

    async Task SavePasswordAsync()
    {
        if (string.IsNullOrEmpty(Password.Text))
        {
            Message.Text = "請輸入密碼。";
            return;
        }
        _settings.SetPassword(Password.Text);
        _settings.Save();
        Password.Clear();
        await _server.DisconnectAsync(); // 舊密碼的登入全部失效
        if (_running) UpdateControls(); else await StartServerAsync();
        if (_running) Message.Text = "密碼已儲存。";
    }

    void Permissions_Click(object? sender, RoutedEventArgs e) => ShowPermissions();

    public void ShowPermissions()
    {
        ShowWindow();
        if (_permissions != null) { _permissions.Activate(); return; }
        _permissions = new PermissionWindow(() => { if (Mac.Relaunch()) Quit(); });
        _permissions.Closed += (_, _) => _permissions = null;
        _permissions.Show(this);
    }

    void PreventSleep_Click(object? sender, RoutedEventArgs e)
    {
        _settings.PreventSleep = PreventSleep.IsChecked == true;
        _settings.Save();
        UpdateSleep();
    }

    async void UseHttps_Click(object? sender, RoutedEventArgs e)
    {
        _settings.UseHttps = UseHttps.IsChecked == true;
        _settings.Save();
        if (!_running) return;
        await StopServerAsync();
        await StartServerAsync();
        if (_running) Message.Text = _settings.UseHttps ? "已切換為 HTTPS 加密連線，請重新掃描 QR Code。" : "已切換為 HTTP 直接連線，請重新掃描 QR Code。";
    }

    /// <summary>有平板連線時,連螢幕也不要關閉,否則平板會看不到畫面。</summary>
    void UpdateSleep() => Mac.KeepAwake(_running, _settings.PreventSleep, _settings.PreventSleep && _connected);

    // ---------- 畫面 ----------

    void ShowClient(string? ip)
    {
        if (!_running) return;
        _connected = Disconnect.IsEnabled = _trayDisconnect.IsEnabled = ip != null;
        UpdateSleep();
        if (ip == null)
        {
            ShowStatus("等待連線", WaitingColor);
            return;
        }
        ShowStatus("連線中 " + ip, ConnectedColor);
        Toast.Show(ip + " 已連線,正在操作這台電腦");
    }

    void ShowStatus(string text, Color color)
    {
        Status.Text = text;
        Dot.Fill = Halo.Fill = new SolidColorBrush(color);
        _tray.ToolTipText = AppTitle + " - " + text;
        _tray.Icon = _trayIcons[color];
    }

    void UpdateControls()
    {
        Toggle.Content = _running ? "停止服務" : "啟動服務";
        Toggle.IsEnabled = UseHttps.IsEnabled = true;
        Port.IsEnabled = !_running;
        CopyUrl.IsEnabled = Urls.IsEnabled = _running && Urls.Items.Count > 0;
        if (!_running) Disconnect.IsEnabled = _trayDisconnect.IsEnabled = false;
        PasswordLabel.Text = _settings.PasswordHash != null ? "連線密碼(已設定,輸入新密碼可更換)" : "連線密碼(第一次使用請先設定)";
    }

    void Urls_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        QrHint.IsVisible = Urls.SelectedItem == null;
        if (Urls.SelectedItem is not string url)
        {
            Qr.Source = null;
            return;
        }
        using var data = QRCodeGenerator.GenerateQrCode(url, QRCodeGenerator.ECCLevel.M);
        using var stream = new MemoryStream(new PngByteQRCode(data).GetGraphic(20, [0x43, 0x32, 0x42], [255, 255, 255], drawQuietZones: false));
        Qr.Source = new Bitmap(stream);
    }

    void CopyUrl_Click(object? sender, RoutedEventArgs e)
    {
        if (Urls.SelectedItem is not string url) return;
        try
        {
            Mac.SetClipboard(url);
            Message.Text = "網址已複製。";
        }
        catch (InvalidOperationException) { Message.Text = "無法寫入剪貼簿,請再試一次。"; }
    }

    void Author_Click(object? sender, RoutedEventArgs e) => Mac.Open("https://kentxchang.blogspot.tw");

    // ---------- 開啟與結束 ----------

    public void ShowWindow()
    {
        Mac.Activate();
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_exiting) return;
        e.Cancel = true;
        Hide();
        if (!_closeTipShown) Toast.Show("程式仍在執行,可從選單列或 Dock 的圖示再次開啟或結束。");
        _closeTipShown = true;
    }

    public void Quit()
    {
        PrepareToExit();
        (Application.Current!.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }

    /// <summary>停止服務並放開按住的按鍵,之後不再攔截關閉視窗。</summary>
    public void PrepareToExit()
    {
        if (_exiting) return;
        _exiting = true;
        if (_running) Task.Run(_server.StopAsync).Wait(3000);
        _running = false;
        CloseOverlays();
        _tray.Dispose();
    }

    /// <summary>程式圖示右下角加上代表狀態的色點。</summary>
    static WindowIcon DrawTrayIcon(Color color)
    {
        const int size = 44; // 選單列圖示的高度是 22 點,Retina 螢幕需要兩倍
        using var source = Resource("icon.png");
        using var logo = SKBitmap.Decode(source);
        using var surface = SKSurface.Create(new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var paint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.High };
        using var image = SKImage.FromBitmap(logo);
        surface.Canvas.DrawImage(image, new SKRect(2, 2, size - 2, size - 2), paint);
        paint.Color = SKColors.White;
        surface.Canvas.DrawCircle(33, 33, 10.5f, paint);
        paint.Color = new SKColor(color.R, color.G, color.B);
        surface.Canvas.DrawCircle(33, 33, 8, paint);
        using var snapshot = surface.Snapshot();
        using var png = snapshot.Encode(SKEncodedImageFormat.Png, 100);
        return new WindowIcon(new MemoryStream(png.ToArray()));
    }
}
