namespace RemoteControl;

/// <summary>管理平板端即時投放的鏡頭畫面或圖片（執行緒安全），通知 PC 顯示層與連線端。</summary>
public sealed class MediaManager
{
    readonly object _lock = new();
    byte[]? _currentJpeg;
    bool _active;

    /// <summary>投影狀態或畫面更新時觸發（參數為最新 JPEG 位元組；null 表示結束投影）。</summary>
    public event Action<byte[]?>? FrameChanged;

    /// <summary>PC 端主動結束投影時觸發（用於通知網頁端同步關閉）。</summary>
    public event Action? ClosedByHost;

    public bool IsActive
    {
        get { lock (_lock) return _active; }
    }

    public void UpdateFrame(byte[] jpegBytes)
    {
        if (jpegBytes.Length == 0) return;
        lock (_lock)
        {
            _currentJpeg = jpegBytes;
            _active = true;
        }
        FrameChanged?.Invoke(jpegBytes);
    }

    public void Close(bool notifyClient = false)
    {
        bool wasActive;
        lock (_lock)
        {
            wasActive = _active || _currentJpeg != null;
            _active = false;
            _currentJpeg = null;
        }
        if (wasActive)
        {
            FrameChanged?.Invoke(null);
            if (notifyClient) ClosedByHost?.Invoke();
        }
    }
}
