using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace RemoteControl;

/// <summary>擷取主螢幕,只把有變動的橫向區段編成 JPEG。</summary>
sealed unsafe class ScreenCapture : IDisposable
{
    /// <summary>由清楚到模糊:縮小比例與 JPEG 品質。使用的範圍由 Quality 決定。</summary>
    public static readonly (double Scale, int Quality)[] Levels = [(1, 90), (1, 75), (1, 55), (.75, 50), (.5, 45), (.4, 35)];

    static readonly ImageCodecInfo JpegCodec =
        ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

    nint _dc, _dib, _oldObject;
    byte* _pixels;
    byte[] _previous = [];
    int _width, _height;
    bool _sendAll;

    /// <returns>false 表示目前無法擷取(例如鎖定畫面)。frame 為 null 表示畫面沒有變動。</returns>
    public bool TryGrab(int level, out Frame? frame)
    {
        frame = null;
        nint screen = GetDC(0);
        try
        {
            int width = GetSystemMetrics(0), height = GetSystemMetrics(1);
            if (width != _width || height != _height) Allocate(screen, width, height);
            if (!BitBlt(_dc, 0, 0, width, height, screen, 0, 0, SRCCOPY))
            {
                _sendAll = true;
                return false;
            }
        }
        finally { ReleaseDC(0, screen); }
        GdiFlush();

        int stride = _width * 4, top = 0, bottom = _height - 1;
        if (!_sendAll)
        {
            while (top < _height && RowUnchanged(top, stride)) top++;
            if (top == _height) return true;
            while (RowUnchanged(bottom, stride)) bottom--;
            top &= ~15; // 對齊 JPEG 區塊,避免接縫
        }
        _sendAll = false;

        int rows = bottom - top + 1;
        new Span<byte>(_pixels + (long)top * stride, rows * stride).CopyTo(_previous.AsSpan(top * stride));
        level = Frame.LevelFor(level, rows, _height);
        frame = new Frame(Encode(top, rows, level), top, rows, level);
        return true;
    }

    bool RowUnchanged(int y, int stride) =>
        new Span<byte>(_pixels + (long)y * stride, stride).SequenceEqual(_previous.AsSpan(y * stride, stride));

    /// <summary>畫面高度,還沒擷取過時是 0。</summary>
    public int Height => _height;

    /// <summary>用指定的畫質,重新編碼上次擷取的一段。</summary>
    public byte[] EncodeAgain(int top, int rows, int level)
    {
        top = Math.Min(top, _height - 1); // 解析度可能剛改變
        return Encode(top, Math.Min(rows, _height - top), level);
    }

    /// <summary>游標位置,單位是傳給平板的畫面像素。</summary>
    public bool TryGetCursor(out (int X, int Y) cursor)
    {
        bool ok = GetCursorPos(out var point);
        cursor = (point.X, point.Y);
        return ok;
    }

    byte[] Encode(int top, int rows, int level)
    {
        var (scale, quality) = Levels[level];
        int stride = _width * 4;
        using var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(Encoder.Quality, (long)quality);
        using var jpeg = new MemoryStream();
        fixed (byte* pixels = _previous)
        {
            using var bitmap = new Bitmap(_width, rows, stride, PixelFormat.Format32bppRgb, (nint)(pixels + (long)top * stride));
            if (scale == 1) bitmap.Save(jpeg, JpegCodec, parameters);
            else
            {
                using var smaller = new Bitmap(Math.Max(1, (int)(_width * scale)), Math.Max(1, (int)(rows * scale)), PixelFormat.Format32bppRgb);
                using (var g = Graphics.FromImage(smaller))
                using (var edge = new ImageAttributes())
                {
                    edge.SetWrapMode(WrapMode.TileFlipXY); // 避免邊緣混入黑色
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.InterpolationMode = InterpolationMode.Bilinear;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    g.DrawImage(bitmap, new Rectangle(0, 0, smaller.Width, smaller.Height), 0, 0, _width, rows, GraphicsUnit.Pixel, edge);
                }
                smaller.Save(jpeg, JpegCodec, parameters);
            }
        }
        return Frame.Pack(_width, _height, top, rows, jpeg.GetBuffer().AsSpan(0, (int)jpeg.Length));
    }

    void Allocate(nint screen, int width, int height)
    {
        Free();
        var info = new BITMAPINFOHEADER
        {
            biSize = sizeof(BITMAPINFOHEADER),
            biWidth = width,
            biHeight = -height, // 負值代表由上往下
            biPlanes = 1,
            biBitCount = 32,
        };
        _dc = CreateCompatibleDC(screen);
        _dib = CreateDIBSection(screen, ref info, 0, out var bits, 0, 0);
        if (_dib == 0) throw new InvalidOperationException("無法建立螢幕擷取緩衝區");
        _oldObject = SelectObject(_dc, _dib);
        _pixels = (byte*)bits;
        _previous = new byte[width * height * 4];
        (_width, _height, _sendAll) = (width, height, true);
    }

    void Free()
    {
        if (_dc == 0) return;
        SelectObject(_dc, _oldObject);
        DeleteObject(_dib);
        DeleteDC(_dc);
        _dc = 0;
    }

    public void Dispose() => Free();

    const int SRCCOPY = 0x00CC0020;

    struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }

    struct POINT { public int X, Y; }

    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT point);
    [DllImport("user32.dll")] static extern nint GetDC(nint window);
    [DllImport("user32.dll")] static extern int ReleaseDC(nint window, nint dc);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    [DllImport("gdi32.dll")] static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] static extern bool GdiFlush();
    [DllImport("gdi32.dll")] static extern bool BitBlt(nint dest, int x, int y, int w, int h, nint src, int sx, int sy, int op);
    [DllImport("gdi32.dll")] static extern nint CreateDIBSection(nint dc, ref BITMAPINFOHEADER info, uint usage, out nint bits, nint section, uint offset);
}
