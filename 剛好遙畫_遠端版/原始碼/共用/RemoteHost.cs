using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RemoteControl;

/// <summary>
/// 在 Cloudflare 網站上登記,取得代碼並等待平板。平板輸入代碼後改用 WebRTC 直接連線,
/// 密碼、畫面和操作都不經過網站。直連失敗時,才經由網站以 SSL 轉送加密後的內容。同時只保留一個遠端連線。
/// </summary>
sealed class RemoteHost(
    Settings settings,
    Func<string> getClipboard,
    Action<string> setClipboard,
    AnnotationManager annotations,
    MediaManager media,
    Func<string, CancellationToken, Task<bool>> approve)
{
    // 關閉代碼;app.js 也會用到
    const int ClosedByNewConnection = 4001, ClosedByHost = 4003;
    const int MaxFailures = 5, MaxPeers = 4;
    const int SiteVersion = 4; // 可以選擇畫質的網站版本
    static readonly TimeSpan LockDuration = TimeSpan.FromMinutes(5), CodeLifetime = TimeSpan.FromMinutes(10),
        ConnectTimeout = TimeSpan.FromSeconds(30), LoginTimeout = TimeSpan.FromMinutes(3), TokenLifetime = TimeSpan.FromHours(12);

    readonly ConcurrentDictionary<string, DateTime> _tokens = new();
    readonly ConcurrentDictionary<string, PeerConnection> _peers = new();
    readonly ConcurrentDictionary<string, RelaySocket?> _relays = new();
    readonly SemaphoreSlim _signalLock = new(1);
    readonly Lock _failureLock = new();
    int _failures;
    DateTime _lastFailure;
    CancellationTokenSource? _stop;
    Task _loop = Task.CompletedTask;
    ClientWebSocket? _signal;
    volatile string _resume = "";
    volatile bool _codeIsFixed;
    RemoteSession? _session;

    /// <summary>連線者改變時觸發,參數是位址(null 表示沒有人連線)和是否經由網站轉送。</summary>
    public event Action<string?, bool>? ClientChanged;
    /// <summary>代碼改變時觸發;null 表示目前沒有代碼。</summary>
    public event Action<string?>? CodeChanged;
    /// <summary>有功能無法使用時觸發(固定代碼重複、網站是舊版),參數是說明。</summary>
    public event Action<string>? Warning;
    /// <summary>與網站的連線狀態;null 表示正常,否則是要顯示的問題。</summary>
    public event Action<string?>? SiteChanged;

    public void Start()
    {
        _resume = NewId();
        _stop = new CancellationTokenSource();
        _loop = Task.Run(() => RunAsync(_stop.Token));
    }

    public async Task StopAsync()
    {
        if (_stop == null) return;
        await DisconnectAsync();
        await _stop.CancelAsync();
        await _loop;
        foreach (var peer in _peers.Values) peer.Dispose();
        foreach (var relay in _relays.Values) relay?.Dispose();
        _stop = null;
    }

    /// <summary>中斷目前連線,並讓已登入的平板必須重新輸入代碼和密碼。</summary>
    public async Task DisconnectAsync()
    {
        _tokens.Clear();
        _resume = NewId();
        if (_session is { } session) await session.CloseAsync(ClosedByHost);
        await SignalAsync(new { t = "resume", id = _resume });
    }

    /// <summary>讓網站分辨固定代碼是同一台電腦重新連線,還是另一台電腦也在使用。</summary>
    string DeviceId => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{settings.HostKey}|{Environment.MachineName}|{Environment.UserName}")));

    static string NewId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    // ---------- 與網站的連線 ----------

    void Prepare(ClientWebSocket socket)
    {
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
        socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(20);
        socket.Options.CollectHttpResponseDetails = true;
        // 沒有 User-Agent 的連線會被 workers.dev 的瀏覽器檢查擋下
        socket.Options.SetRequestHeader("User-Agent", "Mozilla/5.0 (compatible; RemoteDraw/1.0)");
        socket.Options.SetRequestHeader("X-Device", DeviceId);
        if (settings.HostKey != "") socket.Options.SetRequestHeader("X-Host-Key", settings.HostKey);
    }

    async Task RunAsync(CancellationToken stop)
    {
        int failures = 0;
        while (!stop.IsCancellationRequested)
        {
            string problem;
            using (var socket = new ClientWebSocket())
            {
                long start = Environment.TickCount64;
                try
                {
                    Prepare(socket);
                    if (settings.FixedCode != "") socket.Options.SetRequestHeader("X-Fixed-Code", settings.FixedCode);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    timeout.CancelAfter(20_000);
                    await socket.ConnectAsync(new Uri("ws" + settings.SiteUrl[4..] + "/api/host"), timeout.Token);
                    _signal = socket;
                    await SignalAsync(new { t = "resume", id = _resume });
                    SiteChanged?.Invoke(null);
                    using var renewStop = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    var renew = RenewCodeAsync(renewStop.Token);
                    try { await ReceiveSignalsAsync(socket, stop); }
                    finally { renewStop.Cancel(); await renew; }
                    problem = "與網站的連線中斷";
                }
                catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException or JsonException or HttpRequestException)
                {
                    problem = socket.HttpStatusCode switch
                    {
                        HttpStatusCode.Unauthorized => "網站金鑰不正確",
                        HttpStatusCode.NotFound or HttpStatusCode.OK or HttpStatusCode.UpgradeRequired => "這個網址不是剛好遙畫的網站",
                        HttpStatusCode.Forbidden => "網站拒絕連線,可能被學校的網路設備擋下",
                        HttpStatusCode.TooManyRequests => "網站今天的免費額度用完了,早上 8 點後會恢復",
                        HttpStatusCode.ServiceUnavailable or HttpStatusCode.InternalServerError => "網站暫時無法使用",
                        _ => "連不上網站",
                    };
                }
                _signal = null;
                // 連線維持過一段時間,就從最短的間隔重新算起
                failures = Environment.TickCount64 - start > 60_000 ? 0 : failures + 1;
            }
            CodeChanged?.Invoke(null);
            if (stop.IsCancellationRequested) break;
            SiteChanged?.Invoke(problem);
            // 間隔逐漸拉長到 5 分鐘,避免網站有問題時一直消耗免費額度
            var wait = TimeSpan.FromSeconds(Math.Min(300, 2 * Math.Pow(2, Math.Min(failures, 8))));
            try { await Task.Delay(wait, stop); } catch (OperationCanceledException) { }
        }
    }

    /// <summary>代碼只短暫有效;有平板連線時不需要更換。</summary>
    async Task RenewCodeAsync(CancellationToken stop)
    {
        try
        {
            using var timer = new PeriodicTimer(CodeLifetime);
            while (await timer.WaitForNextTickAsync(stop))
                if (!_codeIsFixed) await SignalAsync(new { t = "code" });
        }
        catch (OperationCanceledException) { }
    }

    async Task ReceiveSignalsAsync(ClientWebSocket socket, CancellationToken stop)
    {
        var buffer = new byte[32 * 1024];
        while (true)
        {
            int length = 0;
            ValueWebSocketReceiveResult result;
            do
            {
                if (length == buffer.Length) return;
                result = await socket.ReceiveAsync(buffer.AsMemory(length), stop);
                if (result.MessageType == WebSocketMessageType.Close) return;
                length += result.Count;
            }
            while (!result.EndOfMessage);

            var message = JsonSerializer.Deserialize<Signal>(buffer.AsSpan(0, length), JsonSerializerOptions.Web);
            if (message is { T: "code", Code: { } code })
            {
                _codeIsFixed = message.Fixed;
                CodeChanged?.Invoke(code);
                if (message.V < SiteVersion) Warning?.Invoke("網站是舊版,請用新的「Cloudflare網站」資料夾重新部署,才能使用全部功能。");
                else if (message.Taken) Warning?.Invoke("另一台電腦正在使用這個固定代碼,請換一個。目前先使用臨時代碼。");
            }
            else if (message is { T: "sig", From: { } from, Data: { } data }) OnGuestSignal(from, data, message.Ip ?? "", stop);
        }
    }

    record Signal(string T, string? Code, string? From, SignalData? Data, bool Fixed, bool Taken, int V, string? Ip);
    record SignalData(string? Sdp, string? Candidate, string? Relay);

    async Task SignalAsync(object message)
    {
        if (_signal is not { } socket) return;
        await _signalLock.WaitAsync();
        try { await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message, JsonSerializerOptions.Web), WebSocketMessageType.Text, true, CancellationToken.None); }
        catch (Exception e) when (e is WebSocketException or ObjectDisposedException or InvalidOperationException or OperationCanceledException or IOException) { }
        finally { _signalLock.Release(); }
    }

    // ---------- 平板 ----------

    void OnGuestSignal(string guest, SignalData data, string ip, CancellationToken stop)
    {
        if (data.Relay != null)
        {
            if (_peers.TryGetValue(guest, out var failed)) RemovePeer(guest, failed);
            if (_relays.Count < MaxPeers && _relays.TryAdd(guest, null)) _ = Task.Run(() => ServeRelayAsync(guest, data.Relay, ip, stop));
            return;
        }
        if (data.Candidate != null)
        {
            if (_peers.TryGetValue(guest, out var known)) known.AddCandidate(data.Candidate);
            return;
        }
        if (data.Sdp == null || _peers.Count >= MaxPeers || _peers.ContainsKey(guest)) return;

        var peer = new PeerConnection();
        bool reachable = false;
        peer.LocalDescription += sdp => _ = SignalAsync(new { t = "sig", to = guest, data = new { sdp } });
        peer.LocalCandidate += candidate =>
        {
            if (candidate.Contains("typ srflx")) reachable = true;
            _ = SignalAsync(new { t = "sig", to = guest, data = new { candidate } });
        };
        peer.GatheringCompleted += () => _ = SignalAsync(new { t = "sig", to = guest, data = new { reachable } });
        _peers[guest] = peer;
        if (peer.SetOffer(data.Sdp)) _ = Task.Run(() => ServeAsync(guest, peer, stop));
        else RemovePeer(guest, peer);
    }

    void RemovePeer(string guest, PeerConnection peer)
    {
        _peers.TryRemove(guest, out _);
        peer.Dispose();
    }

    async Task ServeAsync(string guest, PeerConnection peer, CancellationToken stop)
    {
        try
        {
            using var socket = await peer.Opened.WaitAsync(ConnectTimeout, stop);
            await ServeSocketAsync(socket, peer.RemoteAddress, stop);
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or TimeoutException or JsonException) { }
        finally { RemovePeer(guest, peer); }
    }

    /// <summary>平板無法直連,改由網站轉送。金鑰在兩端產生,網站只看得到加密後的內容。</summary>
    async Task ServeRelayAsync(string guest, string guestKeyText, string ip, CancellationToken stop)
    {
        try
        {
            byte[] guestKey = Convert.FromBase64String(guestKeyText);
            if (!RelaySocket.IsPublicKey(guestKey)) return;
            using var own = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            using var web = new ClientWebSocket();
            Prepare(web);
            web.Options.SetRequestHeader("X-Guest", guest);
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop))
            {
                timeout.CancelAfter(ConnectTimeout);
                await web.ConnectAsync(new Uri("ws" + settings.SiteUrl[4..] + "/api/relay"), timeout.Token);
            }
            using var socket = new RelaySocket(web, own, guestKey);
            _relays[guest] = socket;
            await SignalAsync(new { t = "sig", to = guest, data = new { relay = Convert.ToBase64String(RelaySocket.PublicKey(own)) } });
            await ServeSocketAsync(socket, ip, stop);
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or TimeoutException or JsonException or FormatException or CryptographicException or HttpRequestException or IOException) { }
        finally { _relays.TryRemove(guest, out _); }
    }

    async Task ServeSocketAsync(RemoteSocket socket, string address, CancellationToken stop)
    {
        if (!await LoginAsync(socket, address, stop)) return;
        await RunSessionAsync(socket, address);
        await Task.Delay(500, CancellationToken.None); // 讓關閉通知送達
    }

    record LoginRequest(string T, string? Password, string? Token);

    async Task<bool> LoginAsync(RemoteSocket socket, string address, CancellationToken stop)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(LoginTimeout);
        var buffer = new byte[4096];
        while (true)
        {
            var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token);
            if (result.MessageType != WebSocketMessageType.Text || !result.EndOfMessage) return false;
            var request = JsonSerializer.Deserialize<LoginRequest>(buffer.AsSpan(0, result.Count), JsonSerializerOptions.Web);
            if (request?.T != "login") continue;

            string state;
            string token = request.Token ?? NewId();
            if (request.Token != null)
                state = _tokens.TryGetValue(request.Token, out var until) && until > DateTime.UtcNow ? "ok" : "expired";
            else
            {
                state = CheckPassword(request.Password ?? "");
                if (state == "ok" && settings.AskBeforeConnect)
                {
                    await ReplyAsync(new { t = "login", state = "wait" });
                    if (!await AskAsync(socket, address, timeout.Token)) state = "denied";
                }
            }
            if (state == "ok" && request.Token == null) _tokens[token] = DateTime.UtcNow + TokenLifetime;
            await ReplyAsync(new { t = "login", state, token = state == "ok" ? token : null, resume = state == "ok" ? _resume : null, os = Platform.Os, fixedCode = _codeIsFixed, quality = true });
            if (state == "ok")
            {
                _currentToken[socket] = token;
                if (request.Token == null && !_codeIsFixed) await SignalAsync(new { t = "code", burn = true }); // 臨時代碼用過就失效
                return true;
            }
            if (state != "password")
            {
                await Task.Delay(500, stop); // 讓結果先送達
                return false;
            }
        }

        Task ReplyAsync(object message) =>
            socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message, JsonSerializerOptions.Web), WebSocketMessageType.Text, true, timeout.Token);
    }

    readonly ConcurrentDictionary<RemoteSocket, string> _currentToken = new();

    /// <summary>在電腦上詢問是否允許;平板離開或超過 1 分鐘視為不允許。</summary>
    async Task<bool> AskAsync(RemoteSocket socket, string address, CancellationToken token)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        cancel.CancelAfter(TimeSpan.FromMinutes(1));
        var answer = approve(address, cancel.Token);
        while (await Task.WhenAny(answer, Task.Delay(500, CancellationToken.None)) != answer)
            if (socket.State != WebSocketState.Open) cancel.Cancel();
        return await answer;
    }

    string CheckPassword(string password)
    {
        lock (_failureLock)
        {
            if (DateTime.UtcNow - _lastFailure > LockDuration) _failures = 0;
            if (_failures >= MaxFailures) return "locked";
            if (settings.CheckPassword(password)) { _failures = 0; return "ok"; }
            _failures++;
            _lastFailure = DateTime.UtcNow;
            return _failures >= MaxFailures ? "locked" : "password";
        }
    }

    async Task RunSessionAsync(RemoteSocket socket, string address)
    {
        var session = new RemoteSession(socket, getClipboard, setClipboard, annotations, media)
        {
            LoggedOut = () => { if (_currentToken.TryGetValue(socket, out var token)) _tokens.TryRemove(token, out _); },
        };
        if (Interlocked.Exchange(ref _session, session) is { } old)
        {
            await old.CloseAsync(ClosedByNewConnection);
            annotations.Clear();
            media.Close();
        }
        ClientChanged?.Invoke(address, socket.IsRelay);
        try { await session.RunAsync(); }
        finally
        {
            _currentToken.TryRemove(socket, out _);
            if (Interlocked.CompareExchange(ref _session, null, session) == session)
            {
                annotations.Clear();
                media.Close();
                ClientChanged?.Invoke(null, false);
            }
        }
    }
}
