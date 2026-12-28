using System.ComponentModel;

namespace RemoteControl;

/// <summary>共用程式需要、但各系統做法不同的部分。</summary>
static class Platform
{
    public const string Os = "mac";
    public static string? ControlProblem => Mac.CanControl ? null : "電腦尚未允許「輔助使用」權限，目前只能看畫面和畫記。";
    public static bool IsClipboardBusy(Exception e) => e is InvalidOperationException;

    public static bool Open(string url)
    {
        try { Mac.Open(url); return true; }
        catch (Win32Exception) { return false; } // 沒有可用的預設瀏覽器
    }
}
