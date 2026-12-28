using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace RemoteControl;

/// <summary>全螢幕透明、可滑鼠穿透、永遠置頂的 PC 畫記顯示層。</summary>
sealed class AnnotationOverlay : Window
{
    readonly AnnotationCanvas _canvas = new();
    nint _hwnd;

    public AnnotationOverlay()
    {
        Title = "剛好遙畫 畫記層";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        IsHitTestVisible = false;
        ResizeMode = ResizeMode.NoResize;
        Left = 0;
        Top = 0;
        Width = SystemParameters.PrimaryScreenWidth;
        Height = SystemParameters.PrimaryScreenHeight;
        Content = _canvas;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        // 全螢幕透明視窗用顯示卡繪圖時,部分電腦要一秒以上才會更新一次筆跡
        ((HwndSource)PresentationSource.FromVisual(this)).CompositionTarget.RenderMode = RenderMode.SoftwareOnly;
        nint style = GetWindowLongPtr(_hwnd, GWL_EXSTYLE);
        style |= WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
        SetWindowLongPtr(_hwnd, GWL_EXSTYLE, style);
        SyncBounds();
    }

    /// <summary>
    /// 更新畫記內容。清除成空清單時不呼叫 Hide()，改為保持 100% 透明穿透並立即重繪空白透明面，
    /// 徹底避免 Windows 分層視窗在 Hide()/Show() 之間殘留舊緩衝區造成「閃一下舊畫記」。
    /// </summary>
    public void UpdateItems(List<AnnotationItem> items)
    {
        _canvas.SetItems(items);
        if (items.Count > 0)
        {
            if (!IsVisible) Show();
            SyncBounds();
        }
    }

    /// <summary>服務停止時才真正隱藏覆蓋層。</summary>
    public void HideOverlay()
    {
        _canvas.SetItems([]);
        if (IsVisible) Hide();
    }

    void SyncBounds()
    {
        int physW = GetSystemMetrics(0);
        int physH = GetSystemMetrics(1);
        if (_hwnd != 0 && physW > 0 && physH > 0)
        {
            SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, physW, physH,
                SWP_NOACTIVATE | SWP_NOOWNERZORDER);
        }
        else
        {
            Left = 0;
            Top = 0;
            Width = SystemParameters.PrimaryScreenWidth;
            Height = SystemParameters.PrimaryScreenHeight;
        }
    }

    sealed class AnnotationCanvas : FrameworkElement
    {
        List<AnnotationItem> _items = [];

        public AnnotationCanvas() => IsHitTestVisible = false;

        public void SetItems(List<AnnotationItem> items)
        {
            _items = items;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            if (w <= 0 || h <= 0) return;

            // 明確以全透明矩形覆寫整個視窗區域，確保清空時 WPF 渲染執行緒一定將分層緩衝區刷新為完全透明
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));

            foreach (var item in _items) DrawItem(dc, item, w, h);
        }

        static void DrawItem(DrawingContext dc, AnnotationItem item, double w, double h)
        {
            if (item.Points.Count == 0) return;
            Color baseColor = ParseColor(item.Color);
            double scale = h / 1080.0;
            double strokeWidth = Math.Max(1.2, item.Size * scale);

            switch (item.Tool)
            {
                case "pen":
                    DrawFreehand(dc, item.Points, baseColor, strokeWidth, w, h);
                    break;
                case "highlighter":
                {
                    var hlColor = Color.FromArgb(98, baseColor.R, baseColor.G, baseColor.B);
                    DrawFreehand(dc, item.Points, hlColor, Math.Max(6.0, strokeWidth * 2.8), w, h);
                    break;
                }
                case "line":
                {
                    if (item.Points.Count < 2) return;
                    var p1 = ToPoint(item.Points[0], w, h);
                    var p2 = ToPoint(item.Points[1], w, h);
                    dc.DrawLine(CreatePen(baseColor, strokeWidth), p1, p2);
                    break;
                }
                case "arrow":
                {
                    if (item.Points.Count < 2) return;
                    var p1 = ToPoint(item.Points[0], w, h);
                    var p2 = ToPoint(item.Points[1], w, h);
                    var pen = CreatePen(baseColor, strokeWidth);
                    dc.DrawLine(pen, p1, p2);
                    DrawArrowHead(dc, pen, p1, p2, strokeWidth);
                    break;
                }
                case "ellipse":
                {
                    if (item.Points.Count < 2) return;
                    var rect = ToRect(item.Points[0], item.Points[1], w, h);
                    var center = new Point(rect.X + rect.Width / 2, rect.Y + rect.Height / 2);
                    dc.DrawEllipse(null, CreatePen(baseColor, strokeWidth), center, rect.Width / 2, rect.Height / 2);
                    break;
                }
                case "filled-ellipse":
                {
                    if (item.Points.Count < 2) return;
                    var rect = ToRect(item.Points[0], item.Points[1], w, h);
                    var center = new Point(rect.X + rect.Width / 2, rect.Y + rect.Height / 2);
                    var brush = new SolidColorBrush(baseColor);
                    brush.Freeze();
                    dc.DrawEllipse(brush, null, center, rect.Width / 2, rect.Height / 2);
                    break;
                }
                case "rect":
                {
                    if (item.Points.Count < 2) return;
                    var rect = ToRect(item.Points[0], item.Points[1], w, h);
                    dc.DrawRectangle(null, CreatePen(baseColor, strokeWidth), rect);
                    break;
                }
                case "filled-rect":
                {
                    if (item.Points.Count < 2) return;
                    var rect = ToRect(item.Points[0], item.Points[1], w, h);
                    var brush = new SolidColorBrush(baseColor);
                    brush.Freeze();
                    dc.DrawRectangle(brush, null, rect);
                    break;
                }
            }
        }

        static void DrawFreehand(DrawingContext dc, List<double[]> pts, Color color, double strokeWidth, double w, double h)
        {
            if (pts.Count == 1)
            {
                var p = ToPoint(pts[0], w, h);
                var brush = new SolidColorBrush(color);
                brush.Freeze();
                dc.DrawEllipse(brush, null, p, strokeWidth / 2, strokeWidth / 2);
                return;
            }

            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                var first = ToPoint(pts[0], w, h);
                ctx.BeginFigure(first, false, false);
                if (pts.Count == 2)
                {
                    ctx.LineTo(ToPoint(pts[1], w, h), true, true);
                }
                else
                {
                    for (int i = 1; i < pts.Count - 1; i++)
                    {
                        var curr = ToPoint(pts[i], w, h);
                        var next = ToPoint(pts[i + 1], w, h);
                        var mid = new Point((curr.X + next.X) / 2, (curr.Y + next.Y) / 2);
                        ctx.QuadraticBezierTo(curr, mid, true, true);
                    }
                    ctx.LineTo(ToPoint(pts[^1], w, h), true, true);
                }
            }
            geometry.Freeze();
            dc.DrawGeometry(null, CreatePen(color, strokeWidth), geometry);
        }

        static void DrawArrowHead(DrawingContext dc, Pen pen, Point p1, Point p2, double strokeWidth)
        {
            double dx = p2.X - p1.X, dy = p2.Y - p1.Y;
            double len = double.Hypot(dx, dy);
            if (len < 1) return;
            double headLen = Math.Min(len * 0.45, Math.Max(14, strokeWidth * 3.8));
            double angle = Math.Atan2(dy, dx);
            const double spread = Math.PI / 6.2; // ~29 度
            var left = new Point(p2.X - headLen * Math.Cos(angle - spread), p2.Y - headLen * Math.Sin(angle - spread));
            var right = new Point(p2.X - headLen * Math.Cos(angle + spread), p2.Y - headLen * Math.Sin(angle + spread));
            dc.DrawLine(pen, p2, left);
            dc.DrawLine(pen, p2, right);
        }

        static Pen CreatePen(Color color, double thickness)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            var pen = new Pen(brush, thickness)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round,
            };
            pen.Freeze();
            return pen;
        }

        static Point ToPoint(double[] pt, double w, double h) => new(pt[0] * w, pt[1] * h);

        static Rect ToRect(double[] a, double[] b, double w, double h)
        {
            double x1 = a[0] * w, y1 = a[1] * h;
            double x2 = b[0] * w, y2 = b[1] * h;
            return new Rect(Math.Min(x1, x2), Math.Min(y1, y2), Math.Abs(x2 - x1), Math.Abs(y2 - y1));
        }

        static Color ParseColor(string hex)
        {
            try { return (Color)ColorConverter.ConvertFromString(hex); }
            catch { return Color.FromRgb(0xFF, 0x4D, 0x6D); }
        }
    }

    const int GWL_EXSTYLE = -20;
    const int WS_EX_TRANSPARENT = 0x00000020;
    const int WS_EX_TOOLWINDOW = 0x00000080;
    const int WS_EX_NOACTIVATE = 0x08000000;
    static readonly nint HWND_TOPMOST = -1;
    const uint SWP_NOACTIVATE = 0x0010;
    const uint SWP_NOOWNERZORDER = 0x0200;

    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")] static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")] static extern nint SetWindowLongPtr(nint hwnd, int index, nint newLong);
}
