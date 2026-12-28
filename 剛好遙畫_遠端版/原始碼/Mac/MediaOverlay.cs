using System.Runtime.InteropServices;
using static RemoteControl.Mac;

namespace RemoteControl;

/// <summary>全螢幕置頂的電腦鏡頭／圖片即時投影畫面(與平板端顯示完全一致)。</summary>
sealed unsafe partial class MediaOverlay : OverlayPanel
{
    readonly Action _escapePressed;
    nint _picture;

    /// <param name="escapePressed">在電腦按下 Esc 結束投影時執行</param>
    public MediaOverlay(Action escapePressed) : base(order: 1, clickThrough: false)
    {
        _escapePressed = escapePressed;
        Update(() =>
        {
            nint dark = CGColorCreateSRGB(0x14 / 255.0, 0x11 / 255.0, 0x18 / 255.0, 1), fit = Str("resizeAspect");
            Send(Root, Sel("setBackgroundColor:"), dark);
            CGColorRelease(dark);
            _picture = New("CALayer");
            Send(_picture, Sel("setContentsGravity:"), fit);
            Release(fit);
            Send(Root, Sel("addSublayer:"), _picture);
        });
    }

    public void ShowFrame(byte[] jpeg)
    {
        if (!On) return;
        nint image = Decode(jpeg);
        if (image == 0) return; // 忽略損壞或不完整的單張影格
        Update(() =>
        {
            if (FitScreen()) SendRect(_picture, Sel("setFrame:"), new CGRect(0, 0, Width, Height));
            Send(_picture, Sel("setContents:"), image);
        });
        CGImageRelease(image);
        Show();
        CatchEscape(_escapePressed);
    }

    public void HideProjection()
    {
        CatchEscape(null);
        HidePanel();
        Update(() => Send(_picture, Sel("setContents:"), 0));
    }

    public override void Dispose()
    {
        CatchEscape(null);
        Release(_picture);
        _picture = 0;
        base.Dispose();
    }

    static nint Decode(byte[] jpeg)
    {
        nint data = CFDataCreate(0, jpeg, jpeg.Length);
        nint source = CGImageSourceCreateWithData(data, 0);
        CFRelease(data);
        if (source == 0) return 0;
        nint image = CGImageSourceCreateImageAtIndex(source, 0, 0);
        CFRelease(source);
        return image;
    }

    const string ImageIO = "/System/Library/Frameworks/ImageIO.framework/ImageIO";
    [LibraryImport(ImageIO)] private static partial nint CGImageSourceCreateWithData(nint data, nint options);
    [LibraryImport(ImageIO)] private static partial nint CGImageSourceCreateImageAtIndex(nint source, nuint index, nint options);
    [LibraryImport(CG)] private static partial void CGImageRelease(nint image);
    [LibraryImport(CG)] private static partial nint CGColorCreateSRGB(double r, double g, double b, double a);
    [LibraryImport(CG)] private static partial void CGColorRelease(nint color);
    [LibraryImport(CF)] private static partial nint CFDataCreate(nint allocator, byte[] bytes, nint length);
    [LibraryImport(CF)] private static partial void CFRelease(nint obj);
}
