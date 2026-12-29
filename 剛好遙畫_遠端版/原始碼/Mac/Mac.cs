using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RemoteControl;

/// <summary>呼叫 macOS 的共用函式,以及權限、剪貼簿、防止睡眠與快速鍵。</summary>
static unsafe partial class Mac
{
    /// <summary>在其他系統上只能看介面,畫面是模擬的。</summary>
    public static readonly bool On = OperatingSystem.IsMacOS();

    public const string CG = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics",
        CF = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    const string ObjC = "/usr/lib/libobjc.A.dylib",
        AS = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices",
        Carbon = "/System/Library/Frameworks/Carbon.framework/Carbon";

    // ---------- Objective-C ----------

    [LibraryImport(ObjC, EntryPoint = "objc_getClass", StringMarshalling = StringMarshalling.Utf8)] public static partial nint Class(string name);
    [LibraryImport(ObjC, StringMarshalling = StringMarshalling.Utf8)] private static partial nint sel_registerName(string name);
    [LibraryImport(ObjC, StringMarshalling = StringMarshalling.Utf8)] public static partial nint objc_allocateClassPair(nint parent, string name, nint extra);
    [LibraryImport(ObjC)] public static partial void objc_registerClassPair(nint cls);
    [LibraryImport(ObjC, StringMarshalling = StringMarshalling.Utf8)] public static partial byte class_addMethod(nint cls, nint sel, nint imp, string types);
    [LibraryImport(ObjC)] private static partial nint objc_autoreleasePoolPush();
    [LibraryImport(ObjC)] private static partial void objc_autoreleasePoolPop(nint pool);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")] public static partial nint Send(nint obj, nint sel);
    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")] public static partial nint Send(nint obj, nint sel, nint a);
    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")] public static partial nint Send(nint obj, nint sel, nint a, nint b);
    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")] public static partial nint Send(nint obj, nint sel, nint a, nint b, nint c);
    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")] public static partial byte SendBool(nint obj, nint sel, nint a, nint b, nint c, nint* error);
    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")] public static partial byte SendBool(nint obj, nint sel, nint a, nint b);
    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")] public static partial uint SendUInt(nint obj, nint sel);
    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")] public static partial void SendU32(nint obj, nint sel, uint a);
    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")] public static partial void SendByte(nint obj, nint sel, byte a);
    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")] public static partial void SendDouble(nint obj, nint sel, double a);
    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")] public static partial void SendTime(nint obj, nint sel, CMTime a);
    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")] public static partial void SendRect(nint obj, nint sel, CGRect a);
    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")] public static partial void SendRect(nint obj, nint sel, CGRect a, byte b);
    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")] public static partial nint SendWindow(nint obj, nint sel, CGRect rect, nuint style, nuint backing, byte defer);
    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")] private static partial nint SendActivity(nint obj, nint sel, ulong options, nint reason);

    [StructLayout(LayoutKind.Sequential)] public record struct CGPoint(double X, double Y);
    [StructLayout(LayoutKind.Sequential)] public record struct CGRect(double X, double Y, double W, double H);
    [StructLayout(LayoutKind.Sequential)] public struct CMTime { public long Value; public int Scale; public uint Flags; public long Epoch; }

    static readonly ConcurrentDictionary<string, nint> Selectors = new();
    public static nint Sel(string name) => Selectors.GetOrAdd(name, sel_registerName);
    public static nint New(nint cls) => Send(Send(cls, Sel("alloc")), Sel("init"));
    public static nint New(string cls) => New(Class(cls));
    public static void Release(nint obj) { if (obj != 0) Send(obj, Sel("release")); }

    /// <summary>建立字串,用完要自己 Release。</summary>
    public static nint Str(string s)
    {
        nint chars = Marshal.StringToHGlobalUni(s); // UTF-16,內容含有 \0 也能完整保留
        try { return Send(Send(Class("NSString"), Sel("alloc")), Sel("initWithCharacters:length:"), chars, s.Length); }
        finally { Marshal.FreeHGlobal(chars); }
    }

    public static string Text(nint str) => str == 0 ? "" : Marshal.PtrToStringUTF8(Send(str, Sel("UTF8String"))) ?? "";

    /// <summary>回收呼叫 Objective-C 時產生的暫時物件。</summary>
    public readonly ref struct Pool()
    {
        readonly nint _pool = On ? objc_autoreleasePoolPush() : 0;
        public void Dispose() { if (_pool != 0) objc_autoreleasePoolPop(_pool); }
    }

    // ---------- 主螢幕 ----------

    [LibraryImport(CG)] public static partial uint CGMainDisplayID();
    [LibraryImport(CG)] private static partial CGRect CGDisplayBounds(uint id);
    [LibraryImport(CG)] private static partial nint CGDisplayCopyDisplayMode(uint id);
    [LibraryImport(CG)] private static partial nuint CGDisplayModeGetPixelWidth(nint mode);
    [LibraryImport(CG)] private static partial nuint CGDisplayModeGetPixelHeight(nint mode);
    [LibraryImport(CG)] private static partial void CGDisplayModeRelease(nint mode);

    /// <summary>主螢幕的大小,單位是「點」。滑鼠座標與視窗位置都用這個單位,左上角是 (0, 0)。</summary>
    public static (double Width, double Height) MainSize()
    {
        if (!On) return (1280, 800);
        var bounds = CGDisplayBounds(CGMainDisplayID());
        return (bounds.W, bounds.H);
    }

    /// <summary>主螢幕實際的像素。Retina 螢幕會比「點」多。</summary>
    public static (int Width, int Height) MainPixels()
    {
        var (width, height) = MainSize();
        nint mode = On ? CGDisplayCopyDisplayMode(CGMainDisplayID()) : 0;
        if (mode == 0) return ((int)width, (int)height);
        int w = (int)CGDisplayModeGetPixelWidth(mode), h = (int)CGDisplayModeGetPixelHeight(mode);
        CGDisplayModeRelease(mode);
        // 螢幕旋轉時,模式的寬高和實際方向相反
        if (w > h != width > height) (w, h) = (h, w);
        return w >= width ? (w, h) : ((int)width, (int)height);
    }

    // ---------- 程式 ----------

    static nint App => Send(Class("NSApplication"), Sel("sharedApplication"));
    public static void Hide() { if (On) Send(App, Sel("hide:"), 0); }
    public static void Activate() { if (On) Send(App, Sel("activateIgnoringOtherApps:"), 1); }

    static nint _activity;
    static ulong _activityOptions;

    /// <param name="running">服務執行中:不讓 macOS 把背景程式放慢</param>
    /// <param name="system">不讓電腦睡眠</param>
    /// <param name="display">不讓螢幕關閉</param>
    public static void KeepAwake(bool running, bool system, bool display)
    {
        if (!On) return;
        const ulong allowingSleep = 0x00EFFFFF, noSystemSleep = 1UL << 20, noDisplaySleep = 1UL << 40, latencyCritical = 0xFF00000000;
        ulong options = !running ? 0 : allowingSleep | latencyCritical | (system ? noSystemSleep : 0) | (display ? noDisplaySleep : 0);
        if (options == _activityOptions) return;
        _activityOptions = options;
        using var pool = new Pool();
        nint info = Send(Class("NSProcessInfo"), Sel("processInfo")), old = _activity;
        _activity = 0;
        if (options != 0)
        {
            nint reason = Str("平板正在遙控這台電腦");
            _activity = Send(SendActivity(info, Sel("beginActivityWithOptions:reason:"), options, reason), Sel("retain"));
            Release(reason);
        }
        if (old == 0) return;
        Send(info, Sel("endActivity:"), old);
        Release(old);
    }

    /// <summary>.app 的路徑;不是從 .app 執行時為空。</summary>
    static string Bundle
    {
        get
        {
            string path = Environment.ProcessPath ?? "";
            int i = path.IndexOf(".app/Contents/MacOS/", StringComparison.Ordinal);
            return i < 0 ? "" : path[..(i + 4)];
        }
    }

    /// <summary>安排在這個程式結束後重新開啟。</summary>
    public static bool Relaunch()
    {
        if (Bundle == "") return false;
        const string script = "while kill -0 \"$1\" 2>/dev/null; do sleep 0.2; done; open \"$2\"";
        Process.Start("/bin/sh", ["-c", script, "sh", Environment.ProcessId.ToString(), Bundle]).Dispose();
        return true;
    }

    // ---------- 剪貼簿 ----------

    const string PlainText = "public.utf8-plain-text";

    public static string GetClipboard()
    {
        if (!On) return "";
        using var pool = new Pool();
        nint type = Str(PlainText);
        try { return Text(Send(Send(Class("NSPasteboard"), Sel("generalPasteboard")), Sel("stringForType:"), type)); }
        finally { Release(type); }
    }

    public static void SetClipboard(string text)
    {
        if (!On) return;
        using var pool = new Pool();
        nint board = Send(Class("NSPasteboard"), Sel("generalPasteboard")), type = Str(PlainText), value = Str(text);
        try
        {
            Send(board, Sel("clearContents"));
            if (SendBool(board, Sel("setString:forType:"), value, type) == 0) throw new InvalidOperationException("無法寫入剪貼簿");
        }
        finally { Release(type); Release(value); }
    }

    // ---------- 輸入方式(只能在介面執行緒使用) ----------

    [LibraryImport(Carbon)] private static partial nint TISCopyCurrentKeyboardInputSource();
    [LibraryImport(Carbon)] private static partial nint TISCreateInputSourceList(nint filter, byte includeAll);
    [LibraryImport(Carbon)] private static partial nint TISGetInputSourceProperty(nint source, nint key);
    [LibraryImport(Carbon)] private static partial int TISSelectInputSource(nint source);

    /// <summary>讀取 Carbon 匯出的字串常數。</summary>
    static nint CarbonConstant(string name) => *(nint*)NativeLibrary.GetExport(NativeLibrary.Load(Carbon), name);
    static string SourceText(nint source, string property) => Text(TISGetInputSourceProperty(source, CarbonConstant(property)));

    public static string CurrentInputSource()
    {
        using var pool = new Pool();
        nint source = TISCopyCurrentKeyboardInputSource();
        string id = SourceText(source, "kTISPropertyInputSourceID");
        Release(source);
        return id;
    }

    public static void SelectNextInputSource()
    {
        using var pool = new Pool();
        string current = CurrentInputSource(), keyboard = Text(CarbonConstant("kTISCategoryKeyboardInputSource"));
        nint list = TISCreateInputSourceList(0, 0), selectable = CarbonConstant("kTISPropertyInputSourceIsSelectCapable");
        var sources = new List<nint>();
        for (nint i = 0, n = Send(list, Sel("count")); i < n; i++)
        {
            nint source = Send(list, Sel("objectAtIndex:"), i), value = TISGetInputSourceProperty(source, selectable);
            if (value != 0 && (byte)Send(value, Sel("boolValue")) != 0 && SourceText(source, "kTISPropertyInputSourceCategory") == keyboard) sources.Add(source);
        }
        int at = sources.FindIndex(source => SourceText(source, "kTISPropertyInputSourceID") == current);
        if (sources.Count > 1) TISSelectInputSource(sources[(at + 1) % sources.Count]);
        Release(list);
    }

    // ---------- Esc 快速鍵(投影中使用) ----------

    [StructLayout(LayoutKind.Sequential)] struct EventType { public uint Class, Kind; }
    [StructLayout(LayoutKind.Sequential)] struct HotKeyId { public uint Signature, Id; }
    [LibraryImport(Carbon)] private static partial nint GetApplicationEventTarget();
    [LibraryImport(Carbon)] private static partial int InstallEventHandler(nint target, delegate* unmanaged<nint, nint, nint, int> handler, nuint count, EventType* types, nint data, nint* result);
    [LibraryImport(Carbon)] private static partial int RegisterEventHotKey(uint key, uint modifiers, HotKeyId id, nint target, uint options, nint* result);
    [LibraryImport(Carbon)] private static partial int UnregisterEventHotKey(nint hotKey);

    static nint _escape;
    static bool _handlerInstalled;
    static Action? _onEscape;

    [UnmanagedCallersOnly]
    static int OnHotKey(nint next, nint e, nint data)
    {
        _onEscape?.Invoke();
        return 0;
    }

    /// <summary>不論目前使用哪個程式,按下 Esc 都會執行 action;null 表示取消。</summary>
    public static void CatchEscape(Action? action)
    {
        _onEscape = action;
        if (!On || action != null == (_escape != 0)) return;
        if (action == null)
        {
            UnregisterEventHotKey(_escape);
            _escape = 0;
            return;
        }
        if (!_handlerInstalled)
        {
            var type = new EventType { Class = 0x6B657962, Kind = 5 }; // 'keyb',按下快速鍵
            _handlerInstalled = InstallEventHandler(GetApplicationEventTarget(), &OnHotKey, 1, &type, 0, null) == 0;
        }
        nint key;
        if (RegisterEventHotKey(53, 0, new HotKeyId { Signature = 0x4B524454, Id = 1 }, GetApplicationEventTarget(), 0, &key) == 0) _escape = key;
    }

    // ---------- 權限 ----------

    [LibraryImport(CG)] private static partial byte CGPreflightScreenCaptureAccess();
    [LibraryImport(CG)] private static partial byte CGRequestScreenCaptureAccess();
    [LibraryImport(AS)] private static partial byte AXIsProcessTrusted();
    [LibraryImport(AS)] private static partial byte AXIsProcessTrustedWithOptions(nint options);

    /// <summary>「螢幕錄製」權限:把畫面傳到平板需要。打開之後要重新開啟程式才會生效。</summary>
    public static bool CanCapture => !On || CGPreflightScreenCaptureAccess() != 0;

    /// <summary>「輔助使用」權限:用平板操作電腦需要。打開之後立即生效。</summary>
    public static bool CanControl => !On || AXIsProcessTrusted() != 0;

    /// <summary>把程式加入「系統設定」的權限清單,再打開那一頁。</summary>
    public static void AskCapture()
    {
        if (!On) return;
        CGRequestScreenCaptureAccess();
        OpenSettings("Privacy_ScreenCapture");
    }

    public static void AskControl()
    {
        if (!On) return;
        using (var pool = new Pool())
        {
            nint key = Str("AXTrustedCheckOptionPrompt");
            nint yes = Send(Class("NSNumber"), Sel("numberWithBool:"), 1);
            AXIsProcessTrustedWithOptions(Send(Class("NSDictionary"), Sel("dictionaryWithObject:forKey:"), yes, key));
            Release(key);
        }
        OpenSettings("Privacy_Accessibility");
    }

    /// <summary>
    /// 清除這個程式尚未生效的權限紀錄。沒有開發者憑證的程式更新後,系統仍留著舊版的紀錄:
    /// 清單裡看起來已打開,對新版卻無效,要清除後重新允許。全部清除成功時傳回 true。
    /// </summary>
    public static Task<bool> ResetPermissionsAsync() => Task.Run(() =>
    {
        if (!On || Bundle == "") return false;
        bool capture = CanCapture || Reset("ScreenCapture");
        bool control = CanControl || Reset("Accessibility");
        return capture && control;

        static bool Reset(string service)
        {
            try
            {
                using var reset = Process.Start("/usr/bin/tccutil", ["reset", service, "tw.kentxchang.remotedraw.direct"]);
                reset.WaitForExit();
                return reset.ExitCode == 0;
            }
            catch { return false; }
        }
    });

    static void OpenSettings(string page) => Open("x-apple.systempreferences:com.apple.preference.security?" + page);

    public static void Open(string target) => Process.Start(On ? "/usr/bin/open" : "xdg-open", [target]).Dispose();
}
