using System.Net.WebSockets;
using System.Threading.Channels;

namespace RemoteControl;

/// <summary>與平板的一條連線,直連或轉送都用同樣的方式操作,連線後的程式就和區網版相同。</summary>
abstract class RemoteSocket : WebSocket
{
    protected const int MaxMessage = 8 * 1024 * 1024;
    protected const byte Text = 0, Binary = 1, Closing = 2;

    readonly Channel<(byte Kind, byte[] Data)> _received = Channel.CreateUnbounded<(byte, byte[])>(new() { SingleReader = true });
    (byte Kind, byte[] Data) _current;
    int _offset;
    volatile WebSocketState _state = WebSocketState.Open;
    WebSocketCloseStatus? _closeStatus;
    long _lastReceived = Environment.TickCount64;

    /// <summary>經由網站轉送,而不是直連。</summary>
    public abstract bool IsRelay { get; }
    /// <summary>距離上次收到資料的毫秒數。</summary>
    public long Silence => Environment.TickCount64 - Volatile.Read(ref _lastReceived);

    public override WebSocketCloseStatus? CloseStatus => _closeStatus;
    public override string? CloseStatusDescription => null;
    public override string? SubProtocol => null;
    public override WebSocketState State => _state;

    protected void MarkReceived() => Volatile.Write(ref _lastReceived, Environment.TickCount64);

    protected void OnMessage(byte kind, byte[] data)
    {
        MarkReceived();
        if (_state == WebSocketState.Open) _received.Writer.TryWrite((kind, data));
    }

    internal void OnClosed()
    {
        if (_state == WebSocketState.Open) _state = WebSocketState.Aborted;
        _received.Writer.TryComplete();
    }

    public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken token)
    {
        if (_current.Data == null || _offset == _current.Data.Length)
        {
            try { _current = await _received.Reader.ReadAsync(token); }
            catch (ChannelClosedException) { throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely); }
            _offset = 0;
        }
        if (_current.Kind == Closing)
        {
            _closeStatus = WebSocketCloseStatus.NormalClosure;
            return new(0, WebSocketMessageType.Close, true, _closeStatus, null);
        }
        int count = Math.Min(buffer.Count, _current.Data!.Length - _offset);
        _current.Data.AsSpan(_offset, count).CopyTo(buffer);
        _offset += count;
        return new(count, _current.Kind == Text ? WebSocketMessageType.Text : WebSocketMessageType.Binary, _offset == _current.Data.Length);
    }

    protected abstract void SendClose(ushort status);

    public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken token)
    {
        if (_state != WebSocketState.Open) return Task.CompletedTask;
        SendClose((ushort)status);
        _closeStatus = status;
        _state = WebSocketState.CloseSent;
        // 平板收到後會自己關閉;讓等待接收的一方也結束
        _received.Writer.TryComplete();
        return Task.CompletedTask;
    }

    public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken token) => CloseOutputAsync(status, description, token);
    public override void Abort() => OnClosed();
    public override void Dispose() => OnClosed();
}
