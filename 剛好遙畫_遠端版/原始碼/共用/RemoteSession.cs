using System.Net.WebSockets;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RemoteControl;

/// <summary>一個已登入的遠端連線:送出畫面,並執行收到的操作、螢幕畫記與鏡頭／圖片投放。</summary>
sealed class RemoteSession(
    RemoteSocket socket,
    Func<string> getClipboard,
    Action<string> setClipboard,
    AnnotationManager annotations,
    MediaManager media)
{
    const int MaxMessageBytes = 8 * 1024 * 1024;
    // 轉送會用到免費方案每天的訊息數,所以降低張數,平板的確認也會合併後才送來
    readonly int _frameIntervalMs = socket.IsRelay ? 100 : 33;
    readonly int _pingMs = socket.IsRelay ? 15000 : 5000, _silenceMs = socket.IsRelay ? 40000 : 15000; // app.js 也有相同的時間
    readonly int _slowMs = socket.IsRelay ? 450 : 200, _fastMs = socket.IsRelay ? 280 : 90; // 畫面因為網路塞車而多花的時間
    const int RefineDelayMs = 300, StripRows = 128;

    readonly InputSimulator _input = new();
    readonly SemaphoreSlim _sendLock = new(1);
    readonly SemaphoreSlim _framesAllowed = new(socket.IsRelay ? 4 : 2); // 最多 2 張(轉送 4 張)畫面尚未被確認,避免延遲累積
    readonly CancellationTokenSource _cts = new();
    volatile bool _closing;
    long _lastClientSeq;

    // 畫質會依網路速度調整;畫面靜止後,再補傳清楚的內容
    readonly Queue<(long Sent, int Bytes, bool Counts)> _pending = new();
    int _level = Quality.Auto.Best;
    volatile Quality _quality = Quality.Auto;
    long _levelChanged, _upgradeWait = 2500, _shortest = long.MaxValue;

    /// <summary>平板主動斷線,之後不能再用原本的登入。</summary>
    public Action? LoggedOut { get; init; }

    public async Task RunAsync()
    {
        annotations.SyncRequested += OnAnnotationSync;
        media.ClosedByHost += OnMediaClosedByHost;
        var screenTask = Task.Run(SendScreenAsync);
        var pingTask = PingAsync();
        try
        {
            await SendAnnotationSyncAsync(annotations.GetSnapshot());
            if (Platform.ControlProblem is { } problem) await SendJsonAsync(new { t = "notice", s = problem });
            await ReceiveAsync();
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or JsonException) { }
        finally
        {
            annotations.SyncRequested -= OnAnnotationSync;
            media.ClosedByHost -= OnMediaClosedByHost;
            _closing = true;
            _input.ReleaseAll();
            annotations.End();
            _cts.Cancel();
            await screenTask;
            await pingTask;
        }
    }

    void OnMediaClosedByHost()
    {
        if (_closing) return;
        _ = Task.Run(async () =>
        {
            try { await SendJsonAsync(new { t = "media_closed" }); }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException) { }
        });
    }

    void OnAnnotationSync(AnnotationSnapshot snapshot)
    {
        if (_closing) return;
        _ = Task.Run(async () =>
        {
            try { await SendAnnotationSyncAsync(snapshot, fromHost: true); }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException) { }
        });
    }

    Task SendAnnotationSyncAsync(AnnotationSnapshot snapshot, bool fromHost = false) =>
        SendJsonAsync(new
        {
            t = "draw_sync",
            rev = snapshot.Rev,
            ackSeq = Volatile.Read(ref _lastClientSeq),
            fromHost,
            items = snapshot.Items,
            canUndo = snapshot.CanUndo,
            canRedo = snapshot.CanRedo,
        });

    /// <summary>立即停止接受操作,並通知瀏覽器關閉連線。</summary>
    public async Task CloseAsync(int code)
    {
        _closing = true;
        _cts.CancelAfter(2000); // 對方沒有回應時強制中斷
        try
        {
            await _sendLock.WaitAsync(_cts.Token);
            try { await socket.CloseOutputAsync((WebSocketCloseStatus)code, null, _cts.Token); }
            finally { _sendLock.Release(); }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException) { }
    }

    /// <summary>定期確認平板還在;太久沒有回應就中斷,放開按住的按鍵。</summary>
    async Task PingAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(_pingMs));
            while (await timer.WaitForNextTickAsync(_cts.Token))
            {
                if (socket.Silence > _silenceMs) { socket.Abort(); return; }
                await SendJsonAsync(new { t = "ping" });
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException) { }
    }

    async Task SendScreenAsync()
    {
        try
        {
            using var capture = new ScreenCapture();
            (int, int) lastCursor = default;
            bool wasAvailable = true;
            int blurTop = int.MaxValue, blurBottom = 0; // 以較低畫質送出、還沒補清楚的範圍
            long lastChange = 0;
            var quality = _quality;
            while (!_closing)
            {
                long start = Environment.TickCount64;
                await _framesAllowed.WaitAsync(_cts.Token);
                if (quality != _quality)
                {
                    // 改成更清楚的畫質時,目前靜止的畫面也要重新補傳
                    if (_quality.Still < quality.Still) (blurTop, blurBottom) = (0, capture.Height);
                    quality = _quality;
                }
                bool available = capture.TryGrab(Volatile.Read(ref _level), out var frame);
                if (available != wasAvailable)
                {
                    await SendJsonAsync(new { t = "screen", ok = available });
                    wasAvailable = available;
                }
                if (frame is { } changed)
                {
                    lastChange = start;
                    if (changed.Level > quality.Still)
                    {
                        blurTop = Math.Min(blurTop, changed.Top);
                        blurBottom = Math.Max(blurBottom, changed.Top + changed.Rows);
                    }
                    await SendFrameAsync(changed.Data, counts: true);
                }
                else if (available && blurTop < blurBottom && start - lastChange > RefineDelayMs && Idle)
                {
                    int rows = Math.Min(StripRows, blurBottom - blurTop);
                    await SendFrameAsync(capture.EncodeAgain(blurTop, rows, quality.Still), counts: false);
                    blurTop += rows;
                    if (blurTop >= blurBottom) (blurTop, blurBottom) = (int.MaxValue, 0);
                }
                else _framesAllowed.Release();

                if (capture.TryGetCursor(out var cursor) && cursor != lastCursor)
                {
                    await SendJsonAsync(new { t = "cursor", x = cursor.X, y = cursor.Y });
                    lastCursor = cursor;
                }
                int wait = _frameIntervalMs - (int)(Environment.TickCount64 - start);
                if (wait > 0) await Task.Delay(wait, _cts.Token);
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException) { }
    }

    bool Idle { get { lock (_pending) return _pending.Count == 0; } }

    Task SendFrameAsync(byte[] frame, bool counts)
    {
        lock (_pending) _pending.Enqueue((Environment.TickCount64, frame.Length, counts));
        return SendAsync(frame, WebSocketMessageType.Binary);
    }

    /// <summary>平板畫完一張。太慢就降低畫質,持續夠快才慢慢調回來。</summary>
    void OnFrameShown()
    {
        lock (_pending)
        {
            if (!_pending.TryDequeue(out var frame)) return;
            _framesAllowed.Release();
            long now = Environment.TickCount64;
            _shortest = Math.Min(_shortest, now - frame.Sent); // 兩地距離造成的延遲,和畫質無關
            if (!frame.Counts) return;
            long delay = now - frame.Sent - _shortest, since = now - _levelChanged;
            if (delay > _slowMs && _level < _quality.Worst && since > 500)
            {
                // 剛調高就變慢,代表網路撐不住,下次等久一點再試
                _upgradeWait = since < 8000 ? Math.Min(30000, _upgradeWait * 2) : 2500;
                (_level, _levelChanged) = (_level + 1, now);
            }
            else if (delay < _fastMs && _level > _quality.Best && frame.Bytes > 15000 && since > _upgradeWait)
                (_level, _levelChanged) = (_level - 1, now);
        }
    }

    void SetQuality(Quality quality)
    {
        lock (_pending)
        {
            if (quality == _quality) return;
            _quality = quality;
            (_level, _levelChanged, _upgradeWait) = (quality.Best, Environment.TickCount64, 2500);
        }
    }

    async Task ReceiveAsync()
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, _cts.Token);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                if (!_closing) await CloseAsync(1000);
                return;
            }
            message.Write(buffer, 0, result.Count);
            if (message.Length > MaxMessageBytes) return;
            if (!result.EndOfMessage) continue;

            if (result.MessageType == WebSocketMessageType.Binary)
            {
                var payload = message.ToArray();
                message.SetLength(0);
                if (!_closing && payload.Length > 0)
                {
                    media.UpdateFrame(payload);
                    await SendJsonAsync(new { t = "media_ack" });
                }
                continue;
            }

            var command = JsonSerializer.Deserialize<Command>(message.ToArray(), JsonSerializerOptions.Web);
            message.SetLength(0);
            if (command != null && !_closing) await ExecuteAsync(command);
        }
    }

    /// <param name="T">指令種類</param>
    /// <param name="C">按鍵代碼</param>
    /// <param name="S">文字內容</param>
    /// <param name="B">滑鼠鍵</param>
    /// <param name="D">true 為按下</param>
    record Command(
        string T,
        double X,
        double Y,
        string? C,
        string? S,
        int B,
        bool D,
        string? Id = null,
        string? Tool = null,
        string? Color = null,
        double Size = 0,
        double[][]? Pts = null,
        long Seq = 0);

    async Task ExecuteAsync(Command c)
    {
        if (c.Seq > Volatile.Read(ref _lastClientSeq)) Volatile.Write(ref _lastClientSeq, c.Seq);
        switch (c.T)
        {
            case "ack": OnFrameShown(); break;
            case "quality": SetQuality(Quality.From(c.S)); break;
            case "logout": LoggedOut?.Invoke(); break;
            case "move": _input.MoveMouse(c.X, c.Y); break;
            case "button": _input.MouseButton(c.B, c.D); break;
            case "wheel": _input.Wheel((int)c.X, (int)c.Y); break;
            case "key" when c.C != null: _input.Key(c.C, c.D); break;
            case "text" when c.S != null: _input.TypeText(c.S); break;
            case "release": _input.ReleaseAll(); break;
            case "open" when c.S != null:
                string? url = FindUrl(c.S);
                await SendJsonAsync(new { t = "open", ok = url != null && Platform.Open(url), s = url });
                break;
            case "clipset" when !string.IsNullOrEmpty(c.S):
                await SendJsonAsync(new { t = "clipset", ok = TryClipboard(() => setClipboard(c.S)) });
                break;
            case "clipget":
                string text = "";
                bool ok = TryClipboard(() => text = getClipboard());
                await SendJsonAsync(new { t = "clipget", ok, s = text });
                break;
            case "draw_begin" when c.Id != null:
                annotations.Begin(c.Id, c.Tool ?? "pen", c.Color ?? "#FF4D6D", c.Size > 0 ? c.Size : 6, c.X, c.Y);
                break;
            case "draw_point" when c.Id != null:
                annotations.AddPoints(c.Id, c.X, c.Y, c.Pts);
                break;
            case "draw_end":
                await SendAnnotationSyncAsync(annotations.End(c.Id));
                break;
            case "draw_undo":
                await SendAnnotationSyncAsync(annotations.Undo());
                break;
            case "draw_redo":
                await SendAnnotationSyncAsync(annotations.Redo());
                break;
            case "draw_clear":
                await SendAnnotationSyncAsync(annotations.Clear());
                break;
            case "media_close":
                media.Close();
                break;
        }
    }

    /// <summary>從貼上的內容找出網址(手機分享時常夾帶標題文字)。只接受 http/https,避免被用來執行程式或開啟檔案。</summary>
    static string? FindUrl(string text)
    {
        text = text.Trim();
        var match = Regex.Match(text, @"https?://\S+", RegexOptions.IgnoreCase);
        string candidate = match.Success ? match.Value : "https://" + text;
        return Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https"
            && (match.Success || (uri.Host.Contains('.') && !text.Contains("://") && !text.Any(char.IsWhiteSpace)))
            ? uri.AbsoluteUri : null;
    }

    static bool TryClipboard(Action action)
    {
        try { action(); return true; }
        catch (Exception e) when (Platform.IsClipboardBusy(e)) { return false; }
    }

    Task SendJsonAsync(object value) =>
        SendAsync(JsonSerializer.SerializeToUtf8Bytes(value, JsonSerializerOptions.Web), WebSocketMessageType.Text);

    async Task SendAsync(byte[] data, WebSocketMessageType type)
    {
        await _sendLock.WaitAsync(_cts.Token);
        try { if (!_closing) await socket.SendAsync(data, type, true, _cts.Token); }
        finally { _sendLock.Release(); }
    }
}
