namespace RemoteControl;

/// <summary>平板選擇的畫質:可使用的 ScreenCapture.Levels 範圍,以及畫面靜止後補傳的等級。</summary>
sealed record Quality(int Best, int Worst, int Still)
{
    public static readonly Quality
        Auto = new(1, 5, 1),   // 依網路速度調整
        Smooth = new(3, 5, 1), // 動的時候固定縮小,優先維持張數
        Sharp = new(0, 1, 0);  // 不縮小,網路慢時改為減少張數

    public static Quality From(string? name) => name switch { "smooth" => Smooth, "sharp" => Sharp, _ => Auto };
}

/// <summary>一段畫面。Level 是 ScreenCapture.Levels 的編號,0 最清楚。</summary>
readonly record struct Frame(byte[] Data, int Top, int Rows, int Level)
{
    /// <summary>格式:螢幕寬、螢幕高、區段起始 Y、區段高度(各 4 bytes),接著是 JPEG。JPEG 可能縮小過,平板會放大回原本的範圍。</summary>
    public static byte[] Pack(int width, int height, int top, int rows, ReadOnlySpan<byte> jpeg) =>
    [
        .. BitConverter.GetBytes(width),
        .. BitConverter.GetBytes(height),
        .. BitConverter.GetBytes(top),
        .. BitConverter.GetBytes(rows),
        .. jpeg,
    ];

    /// <summary>小範圍的變動(打字、選單)資料不多,不必降太多畫質。</summary>
    public static int LevelFor(int level, int rows, int height) => rows * 6 < height ? Math.Min(level, 2) : level;
}
