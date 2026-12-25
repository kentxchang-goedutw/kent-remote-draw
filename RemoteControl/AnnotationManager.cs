using System.Windows.Media;

namespace RemoteControl;

/// <summary>單一筆畫或幾何圖形資料，座標皆為 0~1 的螢幕相對比例。</summary>
public sealed class AnnotationItem
{
    public string Id { get; init; } = "";
    public string Tool { get; init; } = "pen";
    public string Color { get; init; } = "#FF4D6D";
    public double Size { get; init; } = 6;
    public List<double[]> Points { get; init; } = [];
}

/// <summary>同步給網頁端的畫記狀態快照。</summary>
public sealed record AnnotationSnapshot(
    long Rev,
    IReadOnlyList<AnnotationItem> Items,
    bool CanUndo,
    bool CanRedo);

/// <summary>管理目前顯示在 PC 螢幕上的畫記（執行緒安全），並通知本機覆蓋層與連線中的瀏覽器。</summary>
public sealed class AnnotationManager
{
    const int MaxItems = 300;
    const int MaxPointsPerStroke = 2000;

    readonly object _lock = new();
    readonly List<AnnotationItem> _items = [];
    readonly Stack<AnnotationItem> _redo = new();
    AnnotationItem? _active;
    long _rev;

    /// <summary>畫記視覺內容改變時觸發（用於重繪 PC 覆蓋層與更新主視窗按鈕狀態）。</summary>
    public event Action? Changed;

    /// <summary>PC 端主動清除畫記時觸發（用於同步通知瀏覽器）。</summary>
    public event Action<AnnotationSnapshot>? SyncRequested;

    public bool HasAnnotations
    {
        get
        {
            lock (_lock) return _items.Count > 0 || _active != null;
        }
    }

    public int Count
    {
        get
        {
            lock (_lock) return _items.Count + (_active != null ? 1 : 0);
        }
    }

    public AnnotationSnapshot GetSnapshot()
    {
        lock (_lock) return BuildSnapshotUnlocked();
    }

    /// <summary>取得用於繪製的唯讀複本（包含正在繪製中的筆畫）。</summary>
    public List<AnnotationItem> GetRenderCopy()
    {
        lock (_lock)
        {
            var list = new List<AnnotationItem>(_items.Count + (_active != null ? 1 : 0));
            foreach (var item in _items) list.Add(Clone(item));
            if (_active != null) list.Add(Clone(_active));
            return list;
        }
    }

    public void Begin(string id, string tool, string color, double size, double x, double y)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        string safeTool = NormalizeTool(tool);
        string safeColor = NormalizeColor(color);
        double safeSize = Math.Clamp(size, 1, 48);
        double cx = Math.Clamp(x, 0, 1), cy = Math.Clamp(y, 0, 1);

        lock (_lock)
        {
            if (_active != null) CommitActiveUnlocked();
            var pts = new List<double[]> { new[] { cx, cy } };
            if (!IsFreehand(safeTool)) pts.Add([cx, cy]);
            _active = new AnnotationItem
            {
                Id = id,
                Tool = safeTool,
                Color = safeColor,
                Size = safeSize,
                Points = pts,
            };
            _rev++;
        }
        Changed?.Invoke();
    }

    public void AddPoints(string id, double x, double y, double[][]? batch = null)
    {
        bool updated = false;
        lock (_lock)
        {
            if (_active == null || _active.Id != id) return;
            if (IsFreehand(_active.Tool))
            {
                if (batch is { Length: > 0 })
                {
                    foreach (var pt in batch)
                    {
                        if (pt.Length < 2 || _active.Points.Count >= MaxPointsPerStroke) break;
                        _active.Points.Add([Math.Clamp(pt[0], 0, 1), Math.Clamp(pt[1], 0, 1)]);
                        updated = true;
                    }
                }
                else if (_active.Points.Count < MaxPointsPerStroke)
                {
                    _active.Points.Add([Math.Clamp(x, 0, 1), Math.Clamp(y, 0, 1)]);
                    updated = true;
                }
            }
            else
            {
                double cx = Math.Clamp(x, 0, 1), cy = Math.Clamp(y, 0, 1);
                if (batch is { Length: > 0 } && batch[^1].Length >= 2)
                {
                    cx = Math.Clamp(batch[^1][0], 0, 1);
                    cy = Math.Clamp(batch[^1][1], 0, 1);
                }
                if (_active.Points.Count < 2) _active.Points.Add([cx, cy]);
                else _active.Points[1] = [cx, cy];
                updated = true;
            }
        }
        if (updated) Changed?.Invoke();
    }

    public AnnotationSnapshot End(string? id = null)
    {
        AnnotationSnapshot snapshot;
        lock (_lock)
        {
            if (_active != null && (id == null || _active.Id == id)) CommitActiveUnlocked();
            _rev++;
            snapshot = BuildSnapshotUnlocked();
        }
        Changed?.Invoke();
        return snapshot;
    }

    public AnnotationSnapshot Undo()
    {
        AnnotationSnapshot snapshot;
        lock (_lock)
        {
            if (_active != null) _active = null;
            else if (_items.Count > 0)
            {
                var last = _items[^1];
                _items.RemoveAt(_items.Count - 1);
                _redo.Push(last);
            }
            _rev++;
            snapshot = BuildSnapshotUnlocked();
        }
        Changed?.Invoke();
        return snapshot;
    }

    public AnnotationSnapshot Redo()
    {
        AnnotationSnapshot snapshot;
        lock (_lock)
        {
            if (_redo.Count > 0)
            {
                _active = null;
                _items.Add(_redo.Pop());
            }
            _rev++;
            snapshot = BuildSnapshotUnlocked();
        }
        Changed?.Invoke();
        return snapshot;
    }

    public AnnotationSnapshot Clear(bool notifyClients = false)
    {
        AnnotationSnapshot snapshot;
        lock (_lock)
        {
            _active = null;
            _items.Clear();
            _redo.Clear();
            _rev++;
            snapshot = BuildSnapshotUnlocked();
        }
        Changed?.Invoke();
        if (notifyClients) SyncRequested?.Invoke(snapshot);
        return snapshot;
    }

    void CommitActiveUnlocked()
    {
        if (_active == null) return;
        _items.Add(_active);
        if (_items.Count > MaxItems) _items.RemoveAt(0);
        _redo.Clear();
        _active = null;
    }

    AnnotationSnapshot BuildSnapshotUnlocked()
    {
        var copy = _items.Select(Clone).ToList();
        return new AnnotationSnapshot(_rev, copy, _items.Count > 0, _redo.Count > 0);
    }

    static AnnotationItem Clone(AnnotationItem item) => new()
    {
        Id = item.Id,
        Tool = item.Tool,
        Color = item.Color,
        Size = item.Size,
        Points = item.Points.Select(p => new[] { p[0], p[1] }).ToList(),
    };

    static bool IsFreehand(string tool) => tool is "pen" or "highlighter";

    static string NormalizeTool(string tool) => tool switch
    {
        "pen" or "highlighter" or "line" or "arrow" or "ellipse" or "rect" or "filled-ellipse" or "filled-rect" => tool,
        _ => "pen",
    };

    static string NormalizeColor(string color)
    {
        try
        {
            _ = (Color)ColorConverter.ConvertFromString(color);
            return color;
        }
        catch
        {
            return "#FF4D6D";
        }
    }
}
