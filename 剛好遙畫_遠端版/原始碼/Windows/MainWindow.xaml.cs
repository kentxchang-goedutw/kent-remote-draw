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
    const string AppTitle = "剛好遙畫遠端版";
    const string RelayMessage = "無法直連,已改走 SSL 轉送。這會使用 Cloudflare 免費方案的每日額度(所有電腦共用),用完就會暫停,早上 8 點恢復,不會扣款。";
    static readonly Color StoppedColor = Color.FromRgb(0xA7, 0x99, 0xB3);
    static readonly Color WaitingColor = Color.FromRgb(0x4C, 0xC9, 0xA7);
    static readonly Color ConnectedColor = Color.FromRgb(0xFF, 0x7B, 0x9C);

    readonly Settings _settings = Settings.Load();
    readonly AnnotationManager _annotations = new();
    readonly MediaManager _media = new();
    AnnotationOverlay? _overlay;
    MediaOverlay? _mediaOverlay;
    readonly RemoteHost _server;
    ApproveWindow? _approve;
    string? _code;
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
        _server = new RemoteHost(_settings,
            () => Dispatcher.Invoke(() => Forms.Clipboard.GetText()),
            text => Dispatcher.Invoke(() => Forms.Clipboard.SetDataObject(text, true, 5, 100)),
            _annotations,
            _media,
            ApproveAsync);
        _server.ClientChanged += (address, relay) => Dispatcher.BeginInvoke(() => ShowClient(address, relay));
        _server.CodeChanged += code => Dispatcher.BeginInvoke(() => ShowCode(code));
        _server.Warning += reason => Dispatcher.BeginInvoke(() => { if (_running) Message.Text = reason; });
        _server.SiteChanged += problem => Dispatcher.BeginInvoke(() => ShowSite(problem));
        _annotations.Changed += () => Dispatcher.BeginInvoke(RefreshAnnotations);
        _media.FrameChanged += frame => Dispatcher.BeginInvoke(() => RefreshMedia(frame));

        Site.Text = _settings.SiteUrl;
        SiteKey.Password = _settings.HostKey;
        FixedCode.Text = FormatCode(_settings.FixedCode);
        AutoAllow.IsChecked = !_settings.AskBeforeConnect;
        PreventSleep.IsChecked = _settings.PreventSleep;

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

        ShowCode(null);
        ShowStatus("服務未啟動", StoppedColor);
        UpdateControls();
        _tray.Visible = true;

        Application.Current.SessionEnding += (_, _) => _exiting = true;
        Loaded += (_, _) => { if (Ready) StartServer(); else FocusMissing(); };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        int round = 2; // Windows 11 圓角視窗
        DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 33, ref round, sizeof(int));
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
        _overlay?.Close();
        _overlay = null;
        _mediaOverlay?.Close();
        _mediaOverlay = null;
        await Task.Run(_server.StopAsync);
        _running = false;
        ShowCode(null);
        ShowStatus("服務未啟動", StoppedColor);
        UpdateSleep();
        UpdateControls();
    }

    async void Toggle_Click(object sender, RoutedEventArgs e)
    {
        if (_running) await StopServerAsync(); else StartServer();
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
        UpdateControls();
        if (!_running) StartServer();
        if (_running) Message.Text = "密碼已儲存。";
    }

    async void SaveSite_Click(object sender, RoutedEventArgs e) => await SaveSiteAsync();

    async void Site_KeyDown(object sender, KeyEventArgs e)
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
        _settings.HostKey = SiteKey.Password.Trim();
        _settings.Save();
        StartServer();
    }

    async void SaveCode_Click(object sender, RoutedEventArgs e) => await SaveCodeAsync();

    async void FixedCode_KeyDown(object sender, KeyEventArgs e)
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

    void AutoAllow_Click(object sender, RoutedEventArgs e)
    {
        _settings.AskBeforeConnect = AutoAllow.IsChecked != true;
        _settings.Save();
        Message.Text = _settings.AskBeforeConnect ? "" : "已開啟自動允許。知道代碼和密碼的人都能直接連線,請使用較長的密碼。";
    }

    void PreventSleep_Click(object sender, RoutedEventArgs e)
    {
        _settings.PreventSleep = PreventSleep.IsChecked == true;
        _settings.Save();
        UpdateSleep();
    }

    void UpdateSleep()
    {
        const uint continuous = 0x80000000, systemRequired = 0x00000001;
        SetThreadExecutionState(_running && _settings.PreventSleep ? continuous | systemRequired : continuous);
    }

    // ---------- 畫面 ----------

    void ShowClient(string? address, bool relay)
    {
        if (!_running) return;
        Disconnect.IsEnabled = _trayDisconnect.Enabled = address != null;
        UpdateSleep();
        if (relay) Message.Text = RelayMessage;
        else if (Message.Text == RelayMessage) Message.Text = "";
        if (address == null)
        {
            ShowStatus(_code == null ? "正在連到網站" : "等待連線", _code == null ? StoppedColor : WaitingColor);
            return;
        }
        ShowStatus(relay ? "連線中(SSL 轉送)" : "連線中 " + address, ConnectedColor);
        _tray.ShowBalloonTip(3000, AppTitle, address + " 已連線,正在操作這台電腦" + (relay ? "。這次無法直連,改走 SSL 轉送" : ""), Forms.ToolTipIcon.Info);
    }

    void ShowSite(string? problem)
    {
        if (!_running) return;
        if (problem != null) Message.Text = problem + "。程式會自動重試。";
        else if (Message.Text.EndsWith("自動重試。")) Message.Text = "";
        if (!Disconnect.IsEnabled && problem != null) ShowStatus("連不上網站", StoppedColor);
    }

    /// <summary>詢問是否允許新的平板連線;平板離開時自動關閉視窗。</summary>
    async Task<bool> ApproveAsync(string address, CancellationToken token)
    {
        var answer = new TaskCompletionSource<bool>();
        using var cancelled = token.Register(() => answer.TrySetResult(false));
        ApproveWindow? window = null;
        _ = Dispatcher.BeginInvoke(() =>
        {
            _approve?.Close(); // 同時只問最新的一個
            _approve = window = new ApproveWindow(address, allowed => answer.TrySetResult(allowed));
            window.Show();
            window.Activate();
        });
        bool allowed = await answer.Task;
        _ = Dispatcher.BeginInvoke(() => window?.Close());
        return allowed;
    }

    void ShowStatus(string text, Color color)
    {
        Status.Text = text;
        Dot.Fill = new SolidColorBrush(color);
        // 連線中不閃爍,否則畫面一直有變動,會不斷傳送並消耗轉送的免費額度
        Halo.BeginAnimation(OpacityProperty, color != StoppedColor && color != WaitingColor ? null
            : new DoubleAnimation(.45, .1, TimeSpan.FromSeconds(1.4)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
        _tray.Text = AppTitle + " - " + text;
        _tray.Icon = _trayIcons[color];
    }

    void UpdateControls()
    {
        Toggle.Content = _running ? "停止服務" : "啟動服務";
        Toggle.IsEnabled = true;
        if (!_running) Disconnect.IsEnabled = _trayDisconnect.Enabled = false;
        PasswordLabel.Text = _settings.PasswordHash != null ? "連線密碼(已設定,輸入新密碼可更換)" : "連線密碼(第一次使用請先設定)";
    }

    void ShowCode(string? code)
    {
        _code = _running ? code : null;
        Code.Text = _code == null ? "---- ----" : FormatCode(_code);
        SiteText.Text = _code == null ? "" : _settings.SiteUrl.Replace("https://", "");
        CopyUrl.IsEnabled = _code != null;
        QrHint.Visibility = _code == null ? Visibility.Visible : Visibility.Collapsed;
        if (_running && !Disconnect.IsEnabled) ShowStatus(_code == null ? "正在連到網站" : "等待連線", _code == null ? StoppedColor : WaitingColor);
        if (_code == null)
        {
            Qr.Source = null;
            return;
        }
        // 代碼放在 # 後面,不會送到網站的紀錄裡
        using var data = QRCodeGenerator.GenerateQrCode(_settings.SiteUrl + "/#" + _code, QRCodeGenerator.ECCLevel.M);
        using var stream = new MemoryStream(new PngByteQRCode(data).GetGraphic(10, [0x43, 0x32, 0x42], [255, 255, 255], drawQuietZones: false));
        Qr.Source = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
    }

    void CopyUrl_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Forms.Clipboard.SetDataObject(_settings.SiteUrl, true, 5, 100);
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
