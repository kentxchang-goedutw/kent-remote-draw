using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia.Threading;

namespace RemoteControl;

/// <summary>模擬滑鼠鍵盤,並記住按住的按鍵,斷線時可全部放開。需要「輔助使用」權限。</summary>
sealed unsafe partial class InputSimulator
{
    readonly HashSet<string> _heldKeys = [];
    readonly HashSet<int> _heldButtons = [];
    Mac.CGPoint _at, _downAt;
    long _downTime = -10_000, _movedTime = -10_000;
    int _downButton = -1, _clicks;
    bool _capsLock;

    /// <param name="x">0~1,相對於主螢幕寬度</param>
    /// <param name="y">0~1,相對於主螢幕高度</param>
    public void MoveMouse(double x, double y)
    {
        var (width, height) = Mac.MainSize();
        _at = new(Math.Clamp(x * width, 0, width - 1), Math.Clamp(y * height, 0, height - 1));
        _movedTime = Environment.TickCount64;
        if (_heldButtons.Contains(0)) PostMouse(LeftDragged, 0);
        else if (_heldButtons.Contains(2)) PostMouse(RightDragged, 1);
        else if (_heldButtons.Contains(1)) PostMouse(OtherDragged, 2);
        else PostMouse(Moved, 0);
    }

    public void MouseButton(int button, bool down)
    {
        var (type, number) = (button, down) switch
        {
            (0, true) => (LeftDown, 0u), (0, false) => (LeftUp, 0u),
            (2, true) => (RightDown, 1u), (2, false) => (RightUp, 1u),
            (1, true) => (OtherDown, 2u), (1, false) => (OtherUp, 2u),
            _ => (0u, 0u),
        };
        if (type == 0) return;
        if (!down && !_heldButtons.Contains(button)) return;
        // 移動後立刻按下時,系統回報的游標可能還在舊位置;隔了一段時間才需要查詢,因為電腦本身的滑鼠也會移動
        if (Environment.TickCount64 - _movedTime > 250) _at = CursorPosition();
        if (down)
        {
            _heldButtons.Add(button);
            // macOS 不會自己判斷連點,要告訴它這是第幾下
            long now = Environment.TickCount64;
            bool again = button == _downButton && now - _downTime < 500 && Math.Abs(_at.X - _downAt.X) + Math.Abs(_at.Y - _downAt.Y) < 24;
            _clicks = again ? _clicks % 3 + 1 : 1;
            (_downTime, _downAt, _downButton) = (now, _at, button);
        }
        else _heldButtons.Remove(button);
        PostMouse(type, number);
    }

    double _scrollX, _scrollY;

    /// <summary>網頁送來的是 Windows 滾輪單位(一格 120),換算成 macOS 的像素。</summary>
    public void Wheel(int dx, int dy)
    {
        if (!Mac.On) return;
        _scrollX -= dx * 0.8; // macOS 的水平方向和 Windows 相反
        _scrollY += dy * 0.8;
        int x = (int)_scrollX, y = (int)_scrollY;
        if (x == 0 && y == 0) return;
        _scrollX -= x;
        _scrollY -= y;
        nint e = CGEventCreateScrollWheelEvent2(0, 0, 2, y, x, 0);
        if (e != 0) CGEventSetFlags(e, Modifiers());
        Post(e);
    }

    /// <param name="code">瀏覽器的 KeyboardEvent.code</param>
    public void Key(string code, bool down)
    {
        if (code is "ShowDesktop" or "MissionControl")
        {
            if (down) MissionControl(code == "ShowDesktop");
            return;
        }
        if (code == "SwitchInput")
        {
            if (down) SwitchInput();
            return;
        }
        if (code == "CapsLock")
        {
            if (down) _capsLock = !_capsLock;
            return;
        }
        if (!KeyCodes.TryGetValue(code, out ushort key)) return;
        bool repeat = down && !_heldKeys.Add(code);
        if (!down) _heldKeys.Remove(code);
        if (!Mac.On) return;
        nint e = CGEventCreateKeyboardEvent(0, key, down ? (byte)1 : (byte)0);
        if (e == 0) return;
        // 保留方向鍵、功能鍵自帶的旗標,只替換修飾鍵
        CGEventSetFlags(e, CGEventGetFlags(e) & ~AllModifiers | Modifiers());
        if (repeat) CGEventSetIntegerValueField(e, KeyboardAutorepeat, 1);
        Post(e);
    }

    public void TypeText(string text)
    {
        if (!Mac.On) return;
        var chunk = new StringBuilder();
        var elements = StringInfo.GetTextElementEnumerator(text.ReplaceLineEndings("\n"));
        while (elements.MoveNext())
        {
            string s = elements.GetTextElement();
            if (s is "\n" or "\t")
            {
                TypeChunk(chunk);
                Key(s == "\n" ? "Enter" : "Tab", true);
                Key(s == "\n" ? "Enter" : "Tab", false);
                Thread.Sleep(TypeDelayMs);
                continue;
            }
            if (chunk.Length + s.Length > MaxTypedChars) TypeChunk(chunk);
            chunk.Append(s);
        }
        TypeChunk(chunk);
    }

    static void TypeChunk(StringBuilder chunk)
    {
        if (chunk.Length == 0) return;
        string s = chunk.ToString();
        chunk.Clear();
        foreach (byte down in (byte[])[1, 0])
        {
            nint e = CGEventCreateKeyboardEvent(0, 0, down);
            if (e == 0) return;
            CGEventSetFlags(e, 0);
            fixed (char* p = s) CGEventKeyboardSetUnicodeString(e, (nuint)s.Length, p);
            Post(e);
        }
        Thread.Sleep(TypeDelayMs); // 送太快時,有些程式會漏字
    }

    public void ReleaseAll()
    {
        foreach (var code in _heldKeys.ToArray()) Key(code, false);
        foreach (var button in _heldButtons.ToArray()) MouseButton(button, false);
    }

    /// <summary>先按系統的快速鍵;使用者關閉或改掉快速鍵時,直接切換到下一個輸入方式。</summary>
    void SwitchInput()
    {
        if (!Mac.On) return;
        string before = Dispatcher.UIThread.Invoke(Mac.CurrentInputSource);
        Key("ControlLeft", true);
        Key("Space", true);
        Key("Space", false);
        Key("ControlLeft", false);
        Thread.Sleep(350);
        Dispatcher.UIThread.Invoke(() => { if (Mac.CurrentInputSource() == before) Mac.SelectNextInputSource(); });
    }

    static void MissionControl(bool showDesktop)
    {
        const string app = "/System/Applications/Mission Control.app/Contents/MacOS/Mission Control";
        if (!File.Exists(app)) return;
        Process.Start(app, showDesktop ? ["1"] : []).Dispose();
    }

    ulong Modifiers()
    {
        ulong flags = _capsLock ? CapsLockFlag : 0;
        foreach (var code in _heldKeys)
            flags |= code switch
            {
                "ShiftLeft" or "ShiftRight" => ShiftFlag,
                "ControlLeft" or "ControlRight" => ControlFlag,
                "AltLeft" or "AltRight" => OptionFlag,
                "MetaLeft" or "MetaRight" => CommandFlag,
                _ => 0,
            };
        return flags;
    }

    static readonly Dictionary<string, ushort> KeyCodes = BuildKeyCodes();

    static Dictionary<string, ushort> BuildKeyCodes()
    {
        var map = new Dictionary<string, ushort>
        {
            ["Backspace"] = 51, ["Tab"] = 48, ["Enter"] = 36, ["NumpadEnter"] = 76, ["Escape"] = 53, ["Space"] = 49,
            ["PageUp"] = 116, ["PageDown"] = 121, ["End"] = 119, ["Home"] = 115, ["Insert"] = 114, ["Delete"] = 117,
            ["ArrowLeft"] = 123, ["ArrowRight"] = 124, ["ArrowDown"] = 125, ["ArrowUp"] = 126, ["ContextMenu"] = 110,
            ["MetaLeft"] = 55, ["MetaRight"] = 54, ["ShiftLeft"] = 56, ["ShiftRight"] = 60,
            ["AltLeft"] = 58, ["AltRight"] = 61, ["ControlLeft"] = 59, ["ControlRight"] = 62,
            ["NumpadMultiply"] = 67, ["NumpadAdd"] = 69, ["NumpadSubtract"] = 78, ["NumpadDecimal"] = 65,
            ["NumpadDivide"] = 75, ["NumLock"] = 71,
            ["Semicolon"] = 41, ["Equal"] = 24, ["Comma"] = 43, ["Minus"] = 27, ["Period"] = 47, ["Slash"] = 44,
            ["Backquote"] = 50, ["BracketLeft"] = 33, ["Backslash"] = 42, ["BracketRight"] = 30, ["Quote"] = 39,
            ["IntlBackslash"] = 10,
        };
        // 依序是 A~Z、0~9、數字鍵盤 0~9、F1~F12 的 macOS 按鍵代碼
        ushort[] letters = [0, 11, 8, 2, 14, 3, 5, 4, 34, 38, 40, 37, 46, 45, 31, 35, 12, 15, 1, 17, 32, 9, 13, 7, 16, 6];
        ushort[] digits = [29, 18, 19, 20, 21, 23, 22, 26, 28, 25];
        ushort[] numpad = [82, 83, 84, 85, 86, 87, 88, 89, 91, 92];
        ushort[] functions = [122, 120, 99, 118, 96, 97, 98, 100, 101, 109, 103, 111];
        for (int i = 0; i < 26; i++) map["Key" + (char)('A' + i)] = letters[i];
        for (int i = 0; i < 10; i++) map["Digit" + i] = digits[i];
        for (int i = 0; i < 10; i++) map["Numpad" + i] = numpad[i];
        for (int i = 0; i < 12; i++) map["F" + (i + 1)] = functions[i];
        return map;
    }

    Mac.CGPoint CursorPosition()
    {
        nint e = Mac.On ? CGEventCreate(0) : 0;
        if (e == 0) return _at;
        var at = CGEventGetLocation(e);
        CFRelease(e);
        return at;
    }

    void PostMouse(uint type, uint button)
    {
        if (!Mac.On) return;
        nint e = CGEventCreateMouseEvent(0, type, _at, button);
        if (e == 0) return;
        if (type != Moved) CGEventSetIntegerValueField(e, MouseClickState, _clicks);
        CGEventSetFlags(e, Modifiers());
        Post(e);
    }

    static void Post(nint e)
    {
        if (e == 0) return;
        CGEventPost(0, e);
        CFRelease(e);
    }

    const int TypeDelayMs = 8, MaxTypedChars = 20;
    const uint LeftDown = 1, LeftUp = 2, RightDown = 3, RightUp = 4, Moved = 5, LeftDragged = 6, RightDragged = 7,
        OtherDown = 25, OtherUp = 26, OtherDragged = 27;
    const uint MouseClickState = 1, KeyboardAutorepeat = 8;
    const ulong CapsLockFlag = 0x10000, ShiftFlag = 0x20000, ControlFlag = 0x40000, OptionFlag = 0x80000, CommandFlag = 0x100000,
        AllModifiers = CapsLockFlag | ShiftFlag | ControlFlag | OptionFlag | CommandFlag;

    [LibraryImport(Mac.CG)] private static partial nint CGEventCreate(nint source);
    [LibraryImport(Mac.CG)] private static partial Mac.CGPoint CGEventGetLocation(nint e);
    [LibraryImport(Mac.CG)] private static partial nint CGEventCreateMouseEvent(nint source, uint type, Mac.CGPoint at, uint button);
    [LibraryImport(Mac.CG)] private static partial nint CGEventCreateScrollWheelEvent2(nint source, uint units, uint count, int dy, int dx, int dz);
    [LibraryImport(Mac.CG)] private static partial nint CGEventCreateKeyboardEvent(nint source, ushort key, byte down);
    [LibraryImport(Mac.CG)] private static partial void CGEventKeyboardSetUnicodeString(nint e, nuint length, char* text);
    [LibraryImport(Mac.CG)] private static partial ulong CGEventGetFlags(nint e);
    [LibraryImport(Mac.CG)] private static partial void CGEventSetFlags(nint e, ulong flags);
    [LibraryImport(Mac.CG)] private static partial void CGEventSetIntegerValueField(nint e, uint field, long value);
    [LibraryImport(Mac.CG)] private static partial void CGEventPost(uint tap, nint e);
    [LibraryImport(Mac.CF)] private static partial void CFRelease(nint obj);
}
