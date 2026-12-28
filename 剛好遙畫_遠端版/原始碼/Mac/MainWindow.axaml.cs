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
    const string AppTitle = "剛好遙畫遠端版";
    const string RelayMessage = "無法直連,已改走 SSL 轉送。這會使用 Cloudflare 免費方案的每日額度(所有電腦共用),用完就會暫停,早上 8 點恢復,不會扣款。";
    static readonly Color StoppedColor = Color.Parse("#A799B3");
    static readonly Color WaitingColor = Color.Parse("#4CC9A7");
    static readonly Color ConnectedColor = Color.Parse("#FF7B9C");

    readonly Settings _settings = Settings.Load();
    readonly AnnotationManager _annotations = new();
    readonly MediaManager _media = new();
    readonly RemoteHost _server;
    ApproveWindow? _approve;
    string? _code;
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
        _server = new RemoteHost(_settings,
            () => Dispatcher.UIThread.Invoke(Mac.GetClipboard),
            text => Dispatcher.UIThread.Invoke(() => Mac.SetClipboard(text)),
            _annotations,
            _media,
            ApproveAsync);
        _server.ClientChanged += (address, relay) => Dispatcher.UIThread.Post(() => ShowClient(address, relay));
        _server.CodeChanged += code => Dispatcher.UIThread.Post(() => ShowCode(code));
        _server.Warning += reason => Dispatcher.UIThread.Post(() => { if (_running) Message.Text = reason; });
        _server.SiteChanged += problem => Dispatcher.UIThread.Post(() => ShowSite(problem));
        _annotations.Changed += () => Dispatcher.UIThread.Post(RefreshAnnotations);
        _media.FrameChanged += frame => Dispatcher.UIThread.Post(() => RefreshMedia(frame));

        Site.Text = _settings.SiteUrl;
        SiteKey.Text = _settings.HostKey;
        FixedCode.Text = FormatCode(_settings.FixedCode);
        AutoAllow.IsChecked = !_settings.AskBeforeConnect;
        PreventSleep.IsChecked = _settings.PreventSleep;

        var show = new NativeMenuItem("顯示視窗");
        var quit = new NativeMenuItem("結束程式");
        show.Click += (_, _) => ShowWindow();
        quit.Click += (_, _) => Quit();
        _trayDisconnect.Click += async (_, _) => await _server.DisconnectAsync();
        _trayClearAnnotations.Click += (_, _) => _annotations.Clear(notifyClients: true);
        _trayCloseMedia.Click += (_, _) => _media.Close(notifyClient: true);
        _tray.Menu = new NativeMenu { show, _trayCloseMedia, _trayClearAnnotations, _trayDisconnect, new NativeMenuItemSeparator(), quit };
        TrayIcon.SetIcons(Application.Current!, [_tray]);

        ShowCode(null);
        ShowStatus("服務未啟動", StoppedColor);
        UpdateControls();

        TitleBar.PointerPressed += (_, e) => { if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e); };
        KeyDown += (_, e) => { if (e.Key == Key.W && e.KeyModifiers == KeyModifiers.Meta) Close(); };
        Loaded += OnFirstLoaded;
    }

    static Stream Resource(string name) => typeof(MainWindow).Assembly.GetManifestResourceStream(name)!;

    void OnFirstLoaded(object? sender, RoutedEventArgs e)
    {
        Loaded -= OnFirstLoaded;
        if (Ready) StartServer(); else FocusMissing();
        if (!Mac.CanCapture) ShowPermissions();
    }

    // ---------- 服務 ----------

    bool Ready => _settings.PasswordHash != null && _settings.SiteUrl != "";

    void FocusMissing()
    {
        if (_settings.PasswordHash == null) { Message.Text = "請先設定連線密碼。"; Password.Focus(); }
        else { Message.Text = "請填寫網站網址和金鑰。還沒有網站的話,請依照「部署教學」建立,全程免費。"; Site.Focus(); }
    }

    void StartServer()
    {
        if (!Ready) { FocusMissing(); return; }
        Message.Text = "";
        _running = true;
        ShowStatus("正在連到網站", StoppedColor);
        _server.Start();
        UpdateSleep();
        UpdateControls();
    }

    async Task StopServerAsync()
    {
        Toggle.IsEnabled = false;
        _annotations.Clear();
        _media.Close();
        CloseOverlays();
        await Task.Run(_server.StopAsync);
        _running = _connected = false;
        ShowCode(null);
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
        if (_running) await StopServerAsync(); else StartServer();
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
        UpdateControls();
        if (!_running) StartServer();
        if (_running) Message.Text = "密碼已儲存。";
    }

    async void SaveSite_Click(object? sender, RoutedEventArgs e) => await SaveSiteAsync();

    async void Site_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) await SaveSiteAsync();
    }

    async Task SaveSiteAsync()
    {
        if (!Settings.TryReadSite(Site.Text, out string site))
        {
            Message.Text = "網站網址不正確,應該像 https://remote-draw.您的帳號.workers.dev";
            return;
        }
        if (_running) await StopServerAsync();
        Site.Text = _settings.SiteUrl = site;
        _settings.HostKey = SiteKey.Text?.Trim() ?? "";
        _settings.Save();
        StartServer();
    }

    async void SaveCode_Click(object? sender, RoutedEventArgs e) => await SaveCodeAsync();

    async void FixedCode_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) await SaveCodeAsync();
    }

    async Task SaveCodeAsync()
    {
        if (!Settings.TryReadCode(FixedCode.Text, out string code))
        {
            Message.Text = "固定代碼要剛好 8 位數字。不使用的話請留空。";
            return;
        }
        FixedCode.Text = FormatCode(code);
        _settings.FixedCode = code;
        _settings.Save();
        if (_running) await StopServerAsync(); // 重新登記,原本的連線也會中斷
        StartServer();
        if (_running) Message.Text = code == "" ? "已改用自動更換的代碼。" : "固定代碼已儲存。";
    }

    static string FormatCode(string code) => code == "" ? "" : code[..4] + " " + code[4..];

    void AutoAllow_Click(object? sender, RoutedEventArgs e)
    {
        _settings.AskBeforeConnect = AutoAllow.IsChecked != true;
        _settings.Save();
        Message.Text = _settings.AskBeforeConnect ? "" : "已開啟自動允許。知道代碼和密碼的人都能直接連線,請使用較長的密碼。";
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

    /// <summary>有平板連線時,連螢幕也不要關閉,否則平板會看不到畫面。</summary>
    void UpdateSleep() => Mac.KeepAwake(_running, _settings.PreventSleep, _settings.PreventSleep && _connected);

    // ---------- 畫面 ----------

    void ShowClient(string? address, bool relay)
    {
        if (!_running) return;
        _connected = Disconnect.IsEnabled = _trayDisconnect.IsEnabled = address != null;
        UpdateSleep();
        if (relay) Message.Text = RelayMessage;
        else if (Message.Text == RelayMessage) Message.Text = "";
        if (address == null)
        {
            ShowStatus(_code == null ? "正在連到網站" : "等待連線", _code == null ? StoppedColor : WaitingColor);
            return;
        }
        ShowStatus(relay ? "連線中(SSL 轉送)" : "連線中 " + address, ConnectedColor);
        Toast.Show(address + " 已連線,正在操作這台電腦" + (relay ? "。這次無法直連,改走 SSL 轉送" : ""));
    }

    void ShowSite(string? problem)
    {
        if (!_running) return;
        if (problem != null) Message.Text = problem + "。程式會自動重試。";
        else if (Message.Text?.EndsWith("自動重試。") == true) Message.Text = "";
        if (!Disconnect.IsEnabled && problem != null) ShowStatus("連不上網站", StoppedColor);
    }

    /// <summary>詢問是否允許新的平板連線;平板離開時自動關閉視窗。</summary>
    async Task<bool> ApproveAsync(string address, CancellationToken token)
    {
        var answer = new TaskCompletionSource<bool>();
        using var cancelled = token.Register(() => answer.TrySetResult(false));
        ApproveWindow? window = null;
        Dispatcher.UIThread.Post(() =>
        {
            _approve?.Close(); // 同時只問最新的一個
            _approve = window = new ApproveWindow(address, allowed => answer.TrySetResult(allowed));
            window.Show();
            window.Activate();
        });
        bool allowed = await answer.Task;
        Dispatcher.UIThread.Post(() => window?.Close());
        return allowed;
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
        Toggle.IsEnabled = true;
        if (!_running) Disconnect.IsEnabled = _trayDisconnect.IsEnabled = false;
        PasswordLabel.Text = _settings.PasswordHash != null ? "連線密碼(已設定,輸入新密碼可更換)" : "連線密碼(第一次使用請先設定)";
    }

    void ShowCode(string? code)
    {
        _code = _running ? code : null;
        Code.Text = _code == null ? "---- ----" : FormatCode(_code);
        SiteText.Text = _code == null ? "" : _settings.SiteUrl.Replace("https://", "");
        CopyUrl.IsEnabled = _code != null;
        QrHint.IsVisible = _code == null;
        if (_running && !Disconnect.IsEnabled) ShowStatus(_code == null ? "正在連到網站" : "等待連線", _code == null ? StoppedColor : WaitingColor);
        if (_code == null)
        {
            Qr.Source = null;
            return;
        }
        // 代碼放在 # 後面,不會送到網站的紀錄裡
        using var data = QRCodeGenerator.GenerateQrCode(_settings.SiteUrl + "/#" + _code, QRCodeGenerator.ECCLevel.M);
        using var stream = new MemoryStream(new PngByteQRCode(data).GetGraphic(20, [0x43, 0x32, 0x42], [255, 255, 255], drawQuietZones: false));
        Qr.Source = new Bitmap(stream);
    }

    void CopyUrl_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            Mac.SetClipboard(_settings.SiteUrl);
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
