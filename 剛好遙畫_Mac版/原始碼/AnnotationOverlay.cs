using System.Globalization;
using System.Runtime.InteropServices;
using static RemoteControl.Mac;

namespace RemoteControl;

/// <summary>全螢幕透明、可滑鼠穿透、永遠置頂的電腦畫記顯示層。每一筆畫記是一個向量圖層。</summary>
sealed partial class AnnotationOverlay() : OverlayPanel(order: 2, clickThrough: true)
{
    /// <summary>用來判斷這一筆畫記和上次相比有沒有改變。</summary>
    record struct Drawn(string Id, int Count, double X, double Y, nint Layer);

    readonly List<Drawn> _drawn = [];

    public void UpdateItems(List<AnnotationItem> items)
    {
        if (!On) return;
        if (items.Count == 0) { Update(() => RemoveFrom(0)); HidePanel(); return; }
        Update(() =>
        {
            if (FitScreen()) RemoveFrom(0);
            int same = 0;
            while (same < items.Count && same < _drawn.Count && _drawn[same] == Describe(items[same], _drawn[same].Layer)) same++;
            RemoveFrom(same);
            foreach (var item in items.Skip(same))
            {
                nint layer = CreateLayer(item);
                Send(Root, Sel("addSublayer:"), layer);
                _drawn.Add(Describe(item, layer));
            }
        });
        Show();
    }

    static Drawn Describe(AnnotationItem item, nint layer) =>
        new(item.Id, item.Points.Count, item.Points[^1][0], item.Points[^1][1], layer);

    void RemoveFrom(int index)
    {
        for (int i = index; i < _drawn.Count; i++)
        {
            Send(_drawn[i].Layer, Sel("removeFromSuperlayer"));
            Release(_drawn[i].Layer);
        }
        _drawn.RemoveRange(index, _drawn.Count - index);
    }

    public override void Dispose()
    {
        Update(() => RemoveFrom(0));
        base.Dispose();
    }

    nint CreateLayer(AnnotationItem item)
    {
        double strokeWidth = Math.Max(1.2, item.Size * Height / 1080.0);
        if (item.Tool == "highlighter") strokeWidth = Math.Max(6.0, strokeWidth * 2.8);
        bool dot = item.Points.Count == 1;
        bool filled = dot || item.Tool is "filled-ellipse" or "filled-rect";

        nint path = CGPathCreateMutable();
        var first = ToPoint(item.Points[0]);
        var last = ToPoint(item.Points[^1]);
        var box = new CGRect(Math.Min(first.X, last.X), Math.Min(first.Y, last.Y), Math.Abs(last.X - first.X), Math.Abs(last.Y - first.Y));
        if (dot) CGPathAddEllipseInRect(path, 0, new CGRect(first.X - strokeWidth / 2, first.Y - strokeWidth / 2, strokeWidth, strokeWidth));
        else switch (item.Tool)
        {
            case "ellipse" or "filled-ellipse": CGPathAddEllipseInRect(path, 0, box); break;
            case "rect" or "filled-rect": CGPathAddRect(path, 0, box); break;
            case "line": AddLine(path, first, last); break;
            case "arrow":
                AddLine(path, first, last);
                AddArrowHead(path, first, last, strokeWidth);
                break;
            default: AddFreehand(path, item.Points); break;
        }

        nint layer = New("CAShapeLayer");
        SendDouble(layer, Sel("setContentsScale:"), Scale);
        SendRect(layer, Sel("setFrame:"), new CGRect(0, 0, Width, Height));
        Send(layer, Sel("setPath:"), path);
        CGPathRelease(path);

        int rgb = int.Parse(item.Color.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        nint color = CGColorCreateSRGB((rgb >> 16) / 255.0, (rgb >> 8 & 255) / 255.0, (rgb & 255) / 255.0, item.Tool == "highlighter" ? 98 / 255.0 : 1);
        Send(layer, Sel("setFillColor:"), filled ? color : 0);
        Send(layer, Sel("setStrokeColor:"), filled ? 0 : color);
        CGColorRelease(color);
        SendDouble(layer, Sel("setLineWidth:"), strokeWidth);
        nint round = Str("round");
        Send(layer, Sel("setLineCap:"), round);
        if (item.Tool is not ("rect" or "ellipse")) Send(layer, Sel("setLineJoin:"), round);
        Release(round);
        return layer;
    }

    CGPoint ToPoint(double[] p) => new(p[0] * Width, p[1] * Height);

    static void AddLine(nint path, CGPoint from, CGPoint to)
    {
        CGPathMoveToPoint(path, 0, from.X, from.Y);
        CGPathAddLineToPoint(path, 0, to.X, to.Y);
    }

    void AddFreehand(nint path, List<double[]> points)
    {
        var start = ToPoint(points[0]);
        CGPathMoveToPoint(path, 0, start.X, start.Y);
        for (int i = 1; i < points.Count - 1; i++)
        {
            var current = ToPoint(points[i]);
            var next = ToPoint(points[i + 1]);
            CGPathAddQuadCurveToPoint(path, 0, current.X, current.Y, (current.X + next.X) / 2, (current.Y + next.Y) / 2);
        }
        var end = ToPoint(points[^1]);
        CGPathAddLineToPoint(path, 0, end.X, end.Y);
    }

    static void AddArrowHead(nint path, CGPoint from, CGPoint to, double strokeWidth)
    {
        double dx = to.X - from.X, dy = to.Y - from.Y, length = double.Hypot(dx, dy);
        if (length < 1) return;
        double head = Math.Min(length * 0.45, Math.Max(14, strokeWidth * 3.8)), angle = Math.Atan2(dy, dx);
        const double spread = Math.PI / 6.2; // ~29 度
        foreach (double side in (double[])[angle - spread, angle + spread])
            AddLine(path, to, new(to.X - head * Math.Cos(side), to.Y - head * Math.Sin(side)));
    }

    [LibraryImport(CG)] private static partial nint CGPathCreateMutable();
    [LibraryImport(CG)] private static partial void CGPathRelease(nint path);
    [LibraryImport(CG)] private static partial void CGPathMoveToPoint(nint path, nint transform, double x, double y);
    [LibraryImport(CG)] private static partial void CGPathAddLineToPoint(nint path, nint transform, double x, double y);
    [LibraryImport(CG)] private static partial void CGPathAddQuadCurveToPoint(nint path, nint transform, double cx, double cy, double x, double y);
    [LibraryImport(CG)] private static partial void CGPathAddRect(nint path, nint transform, CGRect rect);
    [LibraryImport(CG)] private static partial void CGPathAddEllipseInRect(nint path, nint transform, CGRect rect);
    [LibraryImport(CG)] private static partial nint CGColorCreateSRGB(double r, double g, double b, double a);
    [LibraryImport(CG)] private static partial void CGColorRelease(nint color);
}
