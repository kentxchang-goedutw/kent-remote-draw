using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace RemoteControl;

/// <summary>與一台平板的 WebRTC 直接連線,底層是 libdatachannel 0.25(MPL-2.0)。</summary>
sealed unsafe partial class PeerConnection : IDisposable
{
    const string Lib = "datachannel";
    // STUN 只用來查詢自己的對外位址,不轉送資料。沒有設定 TURN,所以不會產生轉送費用。
    static readonly string[] IceServers = ["stun:stun.cloudflare.com:3478", "stun:stun.l.google.com:19302"];
    static readonly ConcurrentDictionary<int, PeerConnection> Peers = new();
    static readonly ConcurrentDictionary<int, DataChannelSocket> Sockets = new();

    /// <summary>每張畫面都是一小段突發資料,預設值會在每張之間把速度降下來,所以放寬。</summary>
    static PeerConnection()
    {
        var settings = new SctpSettings { SendBufferSize = 4 << 20, RecvBufferSize = 4 << 20, InitialCongestionWindow = 32, MaxBurst = 32 };
        rtcSetSctpSettings(&settings);
    }

    readonly int _id;
    readonly TaskCompletionSource<DataChannelSocket> _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    DataChannelSocket? _socket;
    int _disposed;

    public event Action<string>? LocalDescription;
    public event Action<string>? LocalCandidate;
    public event Action? GatheringCompleted;

    /// <summary>平板的資料通道開啟時完成。</summary>
    public Task<DataChannelSocket> Opened => _opened.Task;

    public PeerConnection()
    {
        nint[] servers = [.. IceServers.Select(Marshal.StringToCoTaskMemUTF8)];
        try
        {
            fixed (nint* list = servers)
            {
                var config = new Configuration { IceServers = list, IceServersCount = servers.Length };
                _id = rtcCreatePeerConnection(&config);
            }
        }
        finally { foreach (nint server in servers) Marshal.FreeCoTaskMem(server); }
        if (_id < 0) throw new InvalidOperationException("無法建立直接連線");
        Peers[_id] = this;
        rtcSetLocalDescriptionCallback(_id, &OnDescription);
        rtcSetLocalCandidateCallback(_id, &OnCandidate);
        rtcSetGatheringStateChangeCallback(_id, &OnGathering);
        rtcSetStateChangeCallback(_id, &OnState);
        rtcSetDataChannelCallback(_id, &OnDataChannel);
    }

    /// <returns>false 表示內容不正確</returns>
    public bool SetOffer(string sdp) => rtcSetRemoteDescription(_id, sdp, "offer") >= 0;
    public bool AddCandidate(string candidate) => rtcAddRemoteCandidate(_id, candidate, "0") >= 0;

    /// <summary>實際使用的對方位址,顯示用。</summary>
    public string RemoteAddress
    {
        get
        {
            byte* buffer = stackalloc byte[128];
            string text = rtcGetRemoteAddress(_id, buffer, 128) > 0 ? Marshal.PtrToStringUTF8((nint)buffer) ?? "" : "";
            int port = text.LastIndexOf(':');
            return port > 0 ? text[..port] : text;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _socket?.OnClosed();
        _opened.TrySetCanceled();
        // 會等待進行中的回呼結束,所以不能在回呼裡直接執行
        Task.Run(() =>
        {
            if (_socket is { } socket) { rtcDeleteDataChannel(socket.Id); Sockets.TryRemove(socket.Id, out _); }
            rtcClosePeerConnection(_id);
            rtcDeletePeerConnection(_id);
            Peers.TryRemove(_id, out _);
        });
    }

    // ---------- 回呼(在 libdatachannel 的執行緒上,不可以拋出例外或久留) ----------

    static string Text(byte* text) => Marshal.PtrToStringUTF8((nint)text) ?? "";

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnDescription(int pc, byte* sdp, byte* type, void* _)
    {
        if (Peers.TryGetValue(pc, out var peer)) peer.LocalDescription?.Invoke(Text(sdp));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnCandidate(int pc, byte* candidate, byte* mid, void* _)
    {
        if (Peers.TryGetValue(pc, out var peer)) peer.LocalCandidate?.Invoke(Text(candidate));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnGathering(int pc, int state, void* _)
    {
        if (state == 2 && Peers.TryGetValue(pc, out var peer)) peer.GatheringCompleted?.Invoke();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnState(int pc, int state, void* _)
    {
        if (state < 3 || !Peers.TryGetValue(pc, out var peer)) return; // 3 中斷、4 失敗、5 關閉
        peer._socket?.OnClosed();
        peer._opened.TrySetCanceled();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnDataChannel(int pc, int dc, void* _)
    {
        if (!Peers.TryGetValue(pc, out var peer) || peer._socket != null) { rtcClose(dc); return; } // 只接受一條通道
        var socket = peer._socket = Sockets[dc] = new DataChannelSocket(dc);
        rtcSetClosedCallback(dc, &OnClosed);
        rtcSetMessageCallback(dc, &OnMessage);
        rtcSetOpenCallback(dc, &OnOpen);
        if (rtcIsOpen(dc) != 0) peer._opened.TrySetResult(socket);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnOpen(int dc, void* _)
    {
        if (!Sockets.TryGetValue(dc, out var socket)) return;
        foreach (var peer in Peers.Values) if (peer._socket == socket) peer._opened.TrySetResult(socket);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnClosed(int dc, void* _)
    {
        if (Sockets.TryGetValue(dc, out var socket)) socket.OnClosed();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnMessage(int dc, byte* data, int size, void* _)
    {
        if (size > 0 && Sockets.TryGetValue(dc, out var socket)) socket.OnChunk(new ReadOnlySpan<byte>(data, size));
    }

    // ---------- libdatachannel ----------

    [StructLayout(LayoutKind.Sequential)]
    struct Configuration
    {
        public nint* IceServers;
        public int IceServersCount;
        public nint ProxyServer, BindAddress;
        public int CertificateType;
        public nint CertificatePemFile, KeyPemFile, KeyPemPass;
        public int IceTransportPolicy;
        public byte EnableIceTcp, EnableIceUdpMux, DisableAutoNegotiation, ForceMediaTransport;
        public ushort PortRangeBegin, PortRangeEnd;
        public int Mtu, MaxMessageSize;
        public byte DisableFingerprintVerification;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SctpSettings
    {
        public int RecvBufferSize, SendBufferSize, MaxChunksOnQueue, InitialCongestionWindow, MaxBurst, CongestionControlModule,
            DelayedSackTimeMs, MinRetransmitTimeoutMs, MaxRetransmitTimeoutMs, InitialRetransmitTimeoutMs, MaxRetransmitAttempts, HeartbeatIntervalMs;
    }

    [LibraryImport(Lib)] private static partial int rtcSetSctpSettings(SctpSettings* settings);
    [LibraryImport(Lib)] private static partial int rtcCreatePeerConnection(Configuration* config);
    [LibraryImport(Lib)] private static partial int rtcClosePeerConnection(int pc);
    [LibraryImport(Lib)] private static partial int rtcDeletePeerConnection(int pc);
    [LibraryImport(Lib)] private static partial int rtcSetLocalDescriptionCallback(int pc, delegate* unmanaged[Cdecl]<int, byte*, byte*, void*, void> callback);
    [LibraryImport(Lib)] private static partial int rtcSetLocalCandidateCallback(int pc, delegate* unmanaged[Cdecl]<int, byte*, byte*, void*, void> callback);
    [LibraryImport(Lib)] private static partial int rtcSetGatheringStateChangeCallback(int pc, delegate* unmanaged[Cdecl]<int, int, void*, void> callback);
    [LibraryImport(Lib)] private static partial int rtcSetStateChangeCallback(int pc, delegate* unmanaged[Cdecl]<int, int, void*, void> callback);
    [LibraryImport(Lib)] private static partial int rtcSetDataChannelCallback(int pc, delegate* unmanaged[Cdecl]<int, int, void*, void> callback);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] private static partial int rtcSetRemoteDescription(int pc, string sdp, string type);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] private static partial int rtcAddRemoteCandidate(int pc, string candidate, string mid);
    [LibraryImport(Lib)] private static partial int rtcGetRemoteAddress(int pc, byte* buffer, int size);
    [LibraryImport(Lib)] private static partial int rtcSetOpenCallback(int id, delegate* unmanaged[Cdecl]<int, void*, void> callback);
    [LibraryImport(Lib)] private static partial int rtcSetClosedCallback(int id, delegate* unmanaged[Cdecl]<int, void*, void> callback);
    [LibraryImport(Lib)] private static partial int rtcSetMessageCallback(int id, delegate* unmanaged[Cdecl]<int, byte*, int, void*, void> callback);
    [LibraryImport(Lib)] private static partial byte rtcIsOpen(int id);
    [LibraryImport(Lib)] private static partial int rtcClose(int id);
    [LibraryImport(Lib)] private static partial int rtcDeleteDataChannel(int dc);
    [LibraryImport(Lib)] internal static partial int rtcSendMessage(int id, byte* data, int size);
    [LibraryImport(Lib)] internal static partial int rtcGetBufferedAmount(int id);
}

/// <summary>
/// 直連的資料通道。訊息切成 48 KB 以內的小塊,每塊第一個 byte 是種類(0 文字、1 二進位、2 關閉),最高位元代表最後一塊。
/// </summary>
sealed class DataChannelSocket(int id) : RemoteSocket
{
    const int ChunkSize = 48 * 1024, MaxBuffered = 8 * 1024 * 1024;
    const byte Last = 0x80;

    readonly MemoryStream _partial = new();

    public int Id => id;
    public override bool IsRelay => false;

    internal void OnChunk(ReadOnlySpan<byte> chunk)
    {
        MarkReceived();
        if (State != WebSocketState.Open) return;
        if (_partial.Length + chunk.Length > MaxMessage) { OnClosed(); return; }
        _partial.Write(chunk[1..]);
        if ((chunk[0] & Last) == 0) return;
        OnMessage((byte)(chunk[0] & ~Last), _partial.ToArray());
        _partial.SetLength(0);
    }

    /// <summary>一次要傳完整的訊息;同時只能有一個呼叫者。</summary>
    public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool endOfMessage, CancellationToken token)
    {
        while (State == WebSocketState.Open && PeerConnection.rtcGetBufferedAmount(id) > MaxBuffered) await Task.Delay(20, token);
        Send(type == WebSocketMessageType.Text ? Text : Binary, buffer);
    }

    protected override void SendClose(ushort status) => Send(Closing, BitConverter.GetBytes(status));

    unsafe void Send(byte kind, ReadOnlySpan<byte> data)
    {
        Span<byte> chunk = new byte[Math.Min(data.Length, ChunkSize) + 1];
        do
        {
            var part = data[..Math.Min(data.Length, ChunkSize)];
            data = data[part.Length..];
            chunk[0] = (byte)(kind | (data.IsEmpty ? Last : 0));
            part.CopyTo(chunk[1..]);
            fixed (byte* pointer = chunk)
                if (State != WebSocketState.Open || PeerConnection.rtcSendMessage(id, pointer, part.Length + 1) < 0)
                    throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely);
        }
        while (!data.IsEmpty);
    }
}
