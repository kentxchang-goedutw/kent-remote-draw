using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using SkiaSharp;
using static RemoteControl.Mac;

namespace RemoteControl;

/// <summary>用 ScreenCaptureKit 擷取主螢幕,只把有變動的橫向區段編成 JPEG。</summary>
sealed unsafe partial class ScreenCapture : IDisposable
{
    /// <summary>由清楚到模糊:縮小比例與 JPEG 品質。使用的範圍由 Quality 決定。</summary>
    public static readonly (double Scale, int Quality)[] Levels = [(1, 90), (1, 75), (1, 55), (.75, 50), (.5, 45), (.4, 35)];
    const int MaxEdge = 2048; // Retina 螢幕縮到長邊 2048 以內,再大對平板沒有幫助
    const int RetryMs = 1000, CheckMs = 500;

    byte[] _previous = [];
    int _width, _height;
    double _screenWidth, _screenHeight;
    uint _display;
    bool _sendAll;
    long _nextTry, _nextCheck;

    /// <returns>false 表示目前無法擷取(例如沒有權限)。frame 為 null 表示畫面沒有變動。</returns>
    public bool TryGrab(int level, out Frame? frame)
    {
        frame = null;
        if (!On) return TryGrabDemo(level, ref frame);

        long now = Environment.TickCount64;
        if (_stream != 0 && (_dead || (now >= _nextCheck && ScreenChanged()))) Close();
        if (now >= _nextCheck) _nextCheck = now + CheckMs;
        if (_stream == 0)
        {
            if (now < _nextTry || !CanCapture) return false;
            _nextTry = now + RetryMs;
            if (!Open()) { Close(); return false; }
        }

        nint image = Interlocked.Exchange(ref _latest, 0);
        if (image == 0) return true;
        try
        {
            if ((int)CVPixelBufferGetWidth(image) < _width || (int)CVPixelBufferGetHeight(image) < _height
                || CVPixelBufferLockBaseAddress(image, ReadOnly) != 0) return true;
            try { frame = Compare(level, (byte*)CVPixelBufferGetBaseAddress(image), (int)CVPixelBufferGetBytesPerRow(image)); }
            finally { CVPixelBufferUnlockBaseAddress(image, ReadOnly); }
        }
        finally { CFRelease(image); }
        return true;
    }

    /// <summary>游標位置,換算成傳給平板的畫面像素。</summary>
    public bool TryGetCursor(out (int X, int Y) cursor)
    {
        cursor = default;
        if (!On || _width == 0) return false;
        nint e = CGEventCreate(0);
        if (e == 0) return false;
        var at = CGEventGetLocation(e);
        CFRelease(e);
        cursor = ((int)(at.X * _width / _screenWidth), (int)(at.Y * _height / _screenHeight));
        return true;
    }

    Frame? Compare(int level, byte* pixels, int sourceStride)
    {
        int stride = _width * 4, top = 0, bottom = _height - 1;
        if (!_sendAll)
        {
            while (top < _height && RowUnchanged(top)) top++;
            if (top == _height) return null;
            while (RowUnchanged(bottom)) bottom--;
            top &= ~15; // 對齊 JPEG 區塊,避免接縫
        }
        _sendAll = false;
        for (int y = top; y <= bottom; y++)
            new ReadOnlySpan<byte>(pixels + (long)y * sourceStride, stride).CopyTo(_previous.AsSpan(y * stride));
        int rows = bottom - top + 1;
        level = Frame.LevelFor(level, rows, _height);
        return new Frame(Encode(top, rows, level), top, rows, level);

        bool RowUnchanged(int y) =>
            new ReadOnlySpan<byte>(pixels + (long)y * sourceStride, stride).SequenceEqual(_previous.AsSpan(y * stride, stride));
    }

    /// <summary>畫面高度,還沒擷取過時是 0。</summary>
    public int Height => _height;

    /// <summary>用指定的畫質,重新編碼上次擷取的一段。</summary>
    public byte[] EncodeAgain(int top, int rows, int level)
    {
        top = Math.Min(top, _height - 1); // 解析度可能剛改變
        return Encode(top, Math.Min(rows, _height - top), level);
    }

    byte[] Encode(int top, int rows, int level)
    {
        var (scale, quality) = Levels[level];
        var options = new SKJpegEncoderOptions(quality, SKJpegEncoderDownsample.Downsample420, SKJpegEncoderAlphaOption.Ignore);
        fixed (byte* pixels = _previous)
        {
            var info = new SKImageInfo(_width, rows, SKColorType.Bgra8888, SKAlphaType.Opaque);
            using var map = new SKPixmap(info, (nint)(pixels + (long)top * _width * 4), _width * 4);
            using var smaller = scale < 1 ? new SKBitmap(info.WithSize(Math.Max(1, (int)(_width * scale)), Math.Max(1, (int)(rows * scale)))) : null;
            using var target = smaller?.PeekPixels();
            if (target != null) map.ScalePixels(target, SKFilterQuality.Medium);
            using var jpeg = (target ?? map).Encode(options) ?? throw new InvalidOperationException("JPEG 壓縮失敗");
            return Frame.Pack(_width, _height, top, rows, jpeg.AsSpan());
        }
    }

    void Measure()
    {
        (_screenWidth, _screenHeight) = MainSize();
        var (width, height) = MainPixels();
        double ratio = Math.Min(1, (double)MaxEdge / Math.Max(width, height));
        (_width, _height) = ((int)(width * ratio), (int)(height * ratio));
        _previous = new byte[_width * _height * 4];
        _sendAll = true;
    }

    /// <summary>更換主螢幕或解析度後,要重新開始擷取。</summary>
    bool ScreenChanged() => CGMainDisplayID() != _display || MainSize() != (_screenWidth, _screenHeight);

    bool TryGrabDemo(int level, ref Frame? frame)
    {
        if (_width != 0) return true;
        Measure();
        Array.Fill(_previous, (byte)0xE0);
        frame = new Frame(Encode(0, _height, level), 0, _height, level);
        return true;
    }

    // ---------- ScreenCaptureKit ----------

    nint _stream, _output, _latest;
    volatile bool _dead;

    static readonly ConcurrentDictionary<nint, ScreenCapture> Owners = new();
    static readonly Lazy<nint> Framework = new(() => NativeLibrary.Load("/System/Library/Frameworks/ScreenCaptureKit.framework/ScreenCaptureKit"));
    static readonly Lazy<nint> FrameQueue = new(() => dispatch_queue_create("tw.kentxchang.remotedraw.capture", 0));

    /// <summary>接收畫面的 Objective-C 類別。</summary>
    static readonly Lazy<nint> OutputClass = new(() =>
    {
        nint cls = objc_allocateClassPair(Class("NSObject"), "RemoteDrawOutput", 0);
        class_addMethod(cls, Sel("stream:didOutputSampleBuffer:ofType:"), (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, void>)&OnFrame, "v@:@^vq");
        class_addMethod(cls, Sel("stream:didStopWithError:"), (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&OnStop, "v@:@@");
        objc_registerClassPair(cls);
        return cls;
    });

    [UnmanagedCallersOnly]
    static void OnFrame(nint self, nint cmd, nint stream, nint sample, nint type)
    {
        if (type != 0 || !Owners.TryGetValue(self, out var owner)) return;
        nint image = CMSampleBufferGetImageBuffer(sample);
        if (image == 0) return; // 畫面沒有改變
        nint old = Interlocked.Exchange(ref owner._latest, CFRetain(image));
        if (old != 0) CFRelease(old);
    }

    [UnmanagedCallersOnly]
    static void OnStop(nint self, nint cmd, nint stream, nint error)
    {
        if (Owners.TryGetValue(self, out var owner)) owner._dead = true;
    }

    bool Open()
    {
        _ = Framework.Value;
        using var pool = new Pool();
        _display = CGMainDisplayID();
        _dead = false;
        Measure();

        var content = Await(true, block => Send(Class("SCShareableContent"), Sel("getShareableContentWithCompletionHandler:"), block), 8000);
        if (content.Result == 0) return false;
        nint filter = 0;
        nint displays = Send(content.Result, Sel("displays")), count = Send(displays, Sel("count"));
        for (nint i = 0; i < count && filter == 0; i++)
        {
            nint display = Send(displays, Sel("objectAtIndex:"), i);
            if (SendUInt(display, Sel("displayID")) == _display)
                filter = Send(Send(Class("SCContentFilter"), Sel("alloc")), Sel("initWithDisplay:excludingWindows:"), display, Send(Class("NSArray"), Sel("array")));
        }
        Release(content.Result);
        if (filter == 0) return false;

        nint config = New("SCStreamConfiguration"), srgb = Str("kCGColorSpaceSRGB");
        Send(config, Sel("setWidth:"), _width);
        Send(config, Sel("setHeight:"), _height);
        // 間隔設成一半,否則常會多等一次螢幕更新
        SendTime(config, Sel("setMinimumFrameInterval:"), new CMTime { Value = 1, Scale = 60, Flags = 1 });
        SendU32(config, Sel("setPixelFormat:"), 0x42475241); // BGRA
        Send(config, Sel("setColorSpaceName:"), srgb);
        SendByte(config, Sel("setShowsCursor:"), 0); // 游標由網頁另外畫
        Send(config, Sel("setQueueDepth:"), 5);

        _output = New(OutputClass.Value);
        Owners[_output] = this;
        _stream = Send(Send(Class("SCStream"), Sel("alloc")), Sel("initWithFilter:configuration:delegate:"), filter, config, _output);
        Release(filter);
        Release(config);
        Release(srgb);
        nint error = 0;
        return SendBool(_stream, Sel("addStreamOutput:type:sampleHandlerQueue:error:"), _output, 0, FrameQueue.Value, &error) != 0
            && Await(false, block => Send(_stream, Sel("startCaptureWithCompletionHandler:"), block), 8000).Ok;
    }

    void Close()
    {
        using var pool = new Pool();
        if (_stream != 0)
        {
            if (!_dead) Await(false, block => Send(_stream, Sel("stopCaptureWithCompletionHandler:"), block), 2000);
            Release(_stream);
            _stream = 0;
        }
        if (_output != 0)
        {
            Owners.TryRemove(_output, out _);
            Release(_output);
            _output = 0;
        }
        nint last = Interlocked.Exchange(ref _latest, 0);
        if (last != 0) CFRelease(last);
    }

    public void Dispose() { if (On) Close(); }

    // ---------- 等待非同步結果的 block ----------

    [StructLayout(LayoutKind.Sequential)]
    struct Block { public nint Isa; public int Flags, Reserved; public nint Invoke, Descriptor, Waiter; }

    sealed class Waiter
    {
        public readonly ManualResetEventSlim Done = new();
        public nint Result;
        public bool Ok;
    }

    static readonly Lazy<nint> BlockClass = new(() => NativeLibrary.GetExport(NativeLibrary.Load("/usr/lib/libSystem.dylib"), "_NSConcreteGlobalBlock"));
    static readonly nint ContentInfo = MakeDescriptor("v24@?0@8@16"), DoneInfo = MakeDescriptor("v16@?0@8");

    static nint MakeDescriptor(string signature)
    {
        var p = (nint*)NativeMemory.Alloc(24);
        p[0] = 0;
        p[1] = sizeof(Block);
        p[2] = Marshal.StringToCoTaskMemUTF8(signature);
        return (nint)p;
    }

    [UnmanagedCallersOnly]
    static void OnContent(Block* block, nint content, nint error)
    {
        if (content != 0) Send(content, Sel("retain"));
        Finish(block, content, error);
    }

    [UnmanagedCallersOnly]
    static void OnDone(Block* block, nint error) => Finish(block, 0, error);

    static void Finish(Block* block, nint result, nint error)
    {
        var handle = GCHandle.FromIntPtr(block->Waiter);
        var waiter = (Waiter)handle.Target!;
        waiter.Result = result;
        waiter.Ok = error == 0;
        waiter.Done.Set();
        handle.Free();
    }

    static Waiter Await(bool content, Action<nint> call, int timeoutMs)
    {
        var waiter = new Waiter();
        // 呼叫完成後系統還會讀這塊記憶體,所以刻意不釋放(只有幾十個位元組)
        var block = (Block*)NativeMemory.Alloc((nuint)sizeof(Block));
        *block = new Block
        {
            Isa = BlockClass.Value,
            Flags = 1 << 28 | 1 << 30,
            Descriptor = content ? ContentInfo : DoneInfo,
            Waiter = GCHandle.ToIntPtr(GCHandle.Alloc(waiter)),
            Invoke = content ? (nint)(delegate* unmanaged<Block*, nint, nint, void>)&OnContent : (nint)(delegate* unmanaged<Block*, nint, void>)&OnDone,
        };
        call((nint)block);
        waiter.Done.Wait(timeoutMs);
        return waiter;
    }

    const ulong ReadOnly = 1;
    const string CV = "/System/Library/Frameworks/CoreVideo.framework/CoreVideo", CM = "/System/Library/Frameworks/CoreMedia.framework/CoreMedia";
    [LibraryImport(CM)] private static partial nint CMSampleBufferGetImageBuffer(nint sample);
    [LibraryImport(CV)] private static partial int CVPixelBufferLockBaseAddress(nint buffer, ulong flags);
    [LibraryImport(CV)] private static partial int CVPixelBufferUnlockBaseAddress(nint buffer, ulong flags);
    [LibraryImport(CV)] private static partial nint CVPixelBufferGetBaseAddress(nint buffer);
    [LibraryImport(CV)] private static partial nuint CVPixelBufferGetBytesPerRow(nint buffer);
    [LibraryImport(CV)] private static partial nuint CVPixelBufferGetWidth(nint buffer);
    [LibraryImport(CV)] private static partial nuint CVPixelBufferGetHeight(nint buffer);
    [LibraryImport(CF)] private static partial nint CFRetain(nint obj);
    [LibraryImport(CF)] private static partial void CFRelease(nint obj);
    [LibraryImport(CG)] private static partial nint CGEventCreate(nint source);
    [LibraryImport(CG)] private static partial CGPoint CGEventGetLocation(nint e);
    [LibraryImport("/usr/lib/libSystem.dylib", StringMarshalling = StringMarshalling.Utf8)] private static partial nint dispatch_queue_create(string label, nint attr);
}
