using System.Runtime.InteropServices;
using static RemoteControl.Mac;

namespace RemoteControl;

/// <summary>
/// 蓋住整個主螢幕的 macOS 面板。不會搶走焦點,在每個桌面都看得到,
/// 也會顯示在全螢幕播放的簡報上面。只能在介面執行緒使用。
/// </summary>
abstract partial class OverlayPanel : IDisposable
{
    nint _panel;
    (double Width, double Height) _size;
    double _scale;
    bool _visible;

    protected nint Root { get; private set; }
    protected double Width => _size.Width;
    protected double Height => _size.Height;
    protected double Scale => _scale;

    /// <param name="order">數字大的在上面</param>
    protected OverlayPanel(int order, bool clickThrough)
    {
        if (!On) return;
        _ = QuartzCore.Value;
        using var pool = new Pool();
        const nuint nonactivatingPanel = 1 << 7, buffered = 2;
        const int allSpaces = 1 << 0, stationary = 1 << 4, ignoresCycle = 1 << 6, fullScreenAuxiliary = 1 << 8;
        _panel = SendWindow(Send(Class("NSPanel"), Sel("alloc")), Sel("initWithContentRect:styleMask:backing:defer:"),
            new CGRect(0, 0, 100, 100), nonactivatingPanel, buffered, 0);
        SendByte(_panel, Sel("setReleasedWhenClosed:"), 0);
        SendByte(_panel, Sel("setOpaque:"), 0);
        SendByte(_panel, Sel("setHasShadow:"), 0);
        SendByte(_panel, Sel("setHidesOnDeactivate:"), 0);
        SendByte(_panel, Sel("setIgnoresMouseEvents:"), clickThrough ? (byte)1 : (byte)0);
        Send(_panel, Sel("setBackgroundColor:"), Send(Class("NSColor"), Sel("clearColor")));
        Send(_panel, Sel("setCollectionBehavior:"), allSpaces | stationary | ignoresCycle | fullScreenAuxiliary);
        Send(_panel, Sel("setAnimationBehavior:"), 2); // 不要有開關動畫
        Send(_panel, Sel("setLevel:"), CGShieldingWindowLevel() + order); // 比簡報軟體的放映畫面更上層

        // AppKit 會自行改寫 view 本身圖層的方向,所以另外放一層來把左上角設為 (0, 0)
        nint view = Send(_panel, Sel("contentView")), back = New("CALayer");
        Root = New("CALayer");
        SendByte(Root, Sel("setGeometryFlipped:"), 1);
        Send(back, Sel("addSublayer:"), Root);
        Send(view, Sel("setLayer:"), back);
        Release(back);
        SendByte(view, Sel("setWantsLayer:"), 1);
    }

    /// <summary>不要動畫,一次更新完圖層。</summary>
    protected void Update(Action change)
    {
        if (!On) return;
        using var pool = new Pool();
        nint transaction = Class("CATransaction");
        Send(transaction, Sel("begin"));
        SendByte(transaction, Sel("setDisableActions:"), 1);
        change();
        Send(transaction, Sel("commit"));
    }

    /// <summary>配合主螢幕目前的大小。</summary>
    /// <returns>大小有改變時為 true</returns>
    protected bool FitScreen()
    {
        var size = MainSize();
        double scale = MainPixels().Width / size.Width;
        if (size == _size && scale == _scale) return false;
        (_size, _scale) = (size, scale);
        SendRect(_panel, Sel("setFrame:display:"), new CGRect(0, 0, Width, Height), 1);
        SendRect(Root, Sel("setFrame:"), new CGRect(0, 0, Width, Height));
        return true;
    }

    protected void Show()
    {
        if (_visible || !On) return;
        _visible = true;
        Send(_panel, Sel("orderFrontRegardless"));
    }

    protected void HidePanel()
    {
        if (!_visible) return;
        _visible = false;
        Send(_panel, Sel("orderOut:"), 0);
    }

    public virtual void Dispose()
    {
        if (_panel == 0) return;
        using var pool = new Pool();
        HidePanel();
        Send(_panel, Sel("close"));
        Release(Root);
        Release(_panel);
        _panel = Root = 0;
    }

    static readonly Lazy<nint> QuartzCore = new(() => NativeLibrary.Load("/System/Library/Frameworks/QuartzCore.framework/QuartzCore"));
    [LibraryImport(CG)] private static partial int CGShieldingWindowLevel();
}
