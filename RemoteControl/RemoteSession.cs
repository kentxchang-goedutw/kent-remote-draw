using System.ComponentModel;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RemoteControl;

/// <summary>一個已登入的遠端連線:送出畫面,並執行收到的操作、螢幕畫記與鏡頭／圖片投放。</summary>
sealed class RemoteSession(
    WebSocket socket,
    Func<string> getClipboard,
    Action<string> setClipboard,
    AnnotationManager annotations,
    MediaManager media)
{
    const int MaxMessageBytes = 8 * 1024 * 1024;
    const int FrameIntervalMs = 33;

    readonly InputSimulator _input = new();
    readonly SemaphoreSlim _sendLock = new(1);
    readonly SemaphoreSlim _framesAllowed = new(2); // 最多 2 張畫面尚未被確認,避免延遲累積
    readonly CancellationTokenSource _cts = new();
    volatile bool _closing;
    long _lastClientSeq;

    public async Task RunAsync()
    {
        annotations.SyncRequested += OnAnnotationSync;
        media.ClosedByHost += OnMediaClosedByHost;
        var screenTask = Task.Run(SendScreenAsync);
        try
        {
            await SendAnnotationSyncAsync(annotations.GetSnapshot());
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

    async Task SendScreenAsync()
    {
        try
        {
            using var capture = new ScreenCapture();
            POINT lastCursor = default;
            bool wasAvailable = true;
            while (!_closing)
            {
                long start = Environment.TickCount64;
                await _framesAllowed.WaitAsync(_cts.Token);
                bool available = capture.TryGrab(out var frame);
                if (available != wasAvailable)
                {
                    await SendJsonAsync(new { t = "screen", ok = available });
                    wasAvailable = available;
                }
                if (frame != null) await SendAsync(frame, WebSocketMessageType.Binary);
                else _framesAllowed.Release();

                if (GetCursorPos(out var cursor) && !cursor.Equals(lastCursor))
                {
                    await SendJsonAsync(new { t = "cursor", x = cursor.X, y = cursor.Y });
                    lastCursor = cursor;
                }
                int wait = FrameIntervalMs - (int)(Environment.TickCount64 - start);
                if (wait > 0) await Task.Delay(wait, _cts.Token);
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException) { }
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
            case "ack": _framesAllowed.Release(); break;
            case "move": _input.MoveMouse(c.X, c.Y); break;
            case "button": _input.MouseButton(c.B, c.D); break;
            case "wheel": _input.Wheel((int)c.X, (int)c.Y); break;
            case "key" when c.C != null: _input.Key(c.C, c.D); break;
            case "text" when c.S != null: _input.TypeText(c.S); break;
            case "release": _input.ReleaseAll(); break;
            case "open" when c.S != null:
                string? url = FindUrl(c.S);
                await SendJsonAsync(new { t = "open", ok = url != null && TryOpen(url), s = url });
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

    static bool TryOpen(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose(); return true; }
        catch (Win32Exception) { return false; } // 沒有可用的預設瀏覽器
    }

    // 剪貼簿可能正被其他程式占用
    static bool TryClipboard(Action action)
    {
        try { action(); return true; }
        catch (ExternalException) { return false; }
    }

    Task SendJsonAsync(object value) =>
        SendAsync(JsonSerializer.SerializeToUtf8Bytes(value, JsonSerializerOptions.Web), WebSocketMessageType.Text);

    async Task SendAsync(byte[] data, WebSocketMessageType type)
    {
        await _sendLock.WaitAsync(_cts.Token);
        try { if (!_closing) await socket.SendAsync(data, type, true, _cts.Token); }
        finally { _sendLock.Release(); }
    }

    record struct POINT(int X, int Y);

    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT point);
}
