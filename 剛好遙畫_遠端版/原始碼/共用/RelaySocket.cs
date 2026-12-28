using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;

namespace RemoteControl;

/// <summary>
/// 直連失敗時的備援:經由自己的網站以 SSL(wss,TCP 443)轉送。
/// 內容先在兩端加密(ECDH P-256 交換金鑰、AES-256-GCM),網站只轉送密文。
/// 免費方案限制每天的訊息數,所以把短時間內的內容合併成一則再送出。
/// 每則訊息解密後是連續的位元組流,由「種類 1 byte、長度 4 bytes、內容」組成。
/// </summary>
sealed class RelaySocket : RemoteSocket
{
    const int FlushMs = 80, MaxPacket = 512 * 1024, MaxBuffered = 4 * 1024 * 1024, HeaderSize = 5, TagSize = 16;

    readonly ClientWebSocket _socket;
    readonly AesGcm _encrypt, _decrypt;
    readonly CancellationTokenSource _cts = new();
    readonly SemaphoreSlim _ready = new(0, 1);
    readonly Lock _lock = new();
    readonly MemoryStream _outgoing = new(), _incoming = new();
    bool _closeWhenSent;
    int _disposed;

    public override bool IsRelay => true;

    /// <param name="socket">已連上網站的轉送連線</param>
    /// <param name="own">這次連線專用的金鑰</param>
    /// <param name="guestKey">平板的公開金鑰(65 bytes,未壓縮格式)</param>
    public RelaySocket(ClientWebSocket socket, ECDiffieHellman own, byte[] guestKey)
    {
        _socket = socket;
        using var guest = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = guestKey[1..33], Y = guestKey[33..65] },
        });
        byte[] shared = own.DeriveRawSecretAgreement(guest.PublicKey);
        byte[] keys = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 64, [.. guestKey, .. PublicKey(own)], Encoding.ASCII.GetBytes("remote-draw relay v1"));
        _decrypt = new AesGcm(keys.AsSpan(0, 32), TagSize); // 平板到電腦
        _encrypt = new AesGcm(keys.AsSpan(32, 32), TagSize); // 電腦到平板
        _ = Task.Run(ReceiveLoopAsync);
        _ = Task.Run(SendLoopAsync);
    }

    public static bool IsPublicKey(byte[] key) => key.Length == 65 && key[0] == 4;

    public static byte[] PublicKey(ECDiffieHellman key)
    {
        var point = key.ExportParameters(false).Q;
        return [4, .. point.X!, .. point.Y!];
    }

    /// <summary>每個方向的金鑰只用在一條連線,而且依序傳送,所以用流水號當作 nonce。</summary>
    static void WriteNonce(Span<byte> nonce, ulong counter)
    {
        nonce.Clear();
        BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], counter);
    }

    async Task ReceiveLoopAsync()
    {
        var buffer = new byte[64 * 1024];
        var nonce = new byte[12];
        ulong counter = 0;
        using var packet = new MemoryStream();
        try
        {
            while (true)
            {
                var result = await _socket.ReceiveAsync(buffer.AsMemory(), _cts.Token);
                if (result.MessageType != WebSocketMessageType.Binary) break;
                packet.Write(buffer, 0, result.Count);
                if (packet.Length > MaxMessage) break;
                if (!result.EndOfMessage) continue;
                int length = (int)packet.Length - TagSize;
                if (length < 0) break;
                var plain = new byte[length];
                WriteNonce(nonce, counter++);
                _decrypt.Decrypt(nonce, packet.GetBuffer().AsSpan(0, length), packet.GetBuffer().AsSpan(length, TagSize), plain);
                packet.SetLength(0);
                if (!OnPlain(plain)) break;
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or CryptographicException or ObjectDisposedException or IOException) { }
        OnClosed();
    }

    /// <returns>false 表示內容不正確</returns>
    bool OnPlain(byte[] plain)
    {
        _incoming.Write(plain);
        var data = _incoming.GetBuffer().AsSpan(0, (int)_incoming.Length);
        int at = 0;
        while (data.Length - at >= HeaderSize)
        {
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(data[(at + 1)..]);
            if (size > MaxMessage) return false;
            if (data.Length - at - HeaderSize < size) break;
            OnMessage(data[at], data.Slice(at + HeaderSize, (int)size).ToArray());
            at += HeaderSize + (int)size;
        }
        if (at == 0) return true;
        var rest = data[at..].ToArray();
        _incoming.SetLength(0);
        _incoming.Write(rest);
        return true;
    }

    async Task SendLoopAsync()
    {
        var nonce = new byte[12];
        ulong counter = 0;
        long lastSent = 0;
        try
        {
            while (true)
            {
                await _ready.WaitAsync(_cts.Token);
                long wait = lastSent + FlushMs - Environment.TickCount64;
                if (wait > 0 && !_closeWhenSent) await Task.Delay((int)wait, _cts.Token);
                byte[] data;
                bool closing;
                lock (_lock)
                {
                    data = _outgoing.ToArray();
                    _outgoing.SetLength(0);
                    closing = _closeWhenSent;
                }
                for (int at = 0; at < data.Length; at += MaxPacket)
                {
                    int length = Math.Min(MaxPacket, data.Length - at);
                    var packet = new byte[length + TagSize];
                    WriteNonce(nonce, counter++);
                    _encrypt.Encrypt(nonce, data.AsSpan(at, length), packet.AsSpan(0, length), packet.AsSpan(length));
                    await _socket.SendAsync(packet.AsMemory(), WebSocketMessageType.Binary, true, _cts.Token);
                }
                lastSent = Environment.TickCount64;
                if (closing) return;
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException or IOException) { OnClosed(); }
    }

    void Queue(byte kind, ReadOnlySpan<byte> data)
    {
        Span<byte> header = stackalloc byte[HeaderSize];
        header[0] = kind;
        BinaryPrimitives.WriteInt32LittleEndian(header[1..], data.Length);
        lock (_lock)
        {
            _outgoing.Write(header);
            _outgoing.Write(data);
            if (kind == Closing) _closeWhenSent = true;
            if (_ready.CurrentCount == 0) _ready.Release();
        }
    }

    public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool endOfMessage, CancellationToken token)
    {
        while (State == WebSocketState.Open && Buffered > MaxBuffered) await Task.Delay(20, token);
        if (State != WebSocketState.Open) throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely);
        Queue(type == WebSocketMessageType.Text ? Text : Binary, buffer);
    }

    long Buffered { get { lock (_lock) return _outgoing.Length; } }

    protected override void SendClose(ushort status) => Queue(Closing, BitConverter.GetBytes(status));

    public override void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        OnClosed();
        _cts.Cancel();
        _socket.Dispose();
    }
}
