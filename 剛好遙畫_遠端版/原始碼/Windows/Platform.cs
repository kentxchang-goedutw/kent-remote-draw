using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RemoteControl;

/// <summary>共用程式需要、但各系統做法不同的部分。</summary>
static class Platform
{
    public const string Os = "win";
    public static string? ControlProblem => null;
    public static bool IsClipboardBusy(Exception e) => e is ExternalException; // 剪貼簿可能正被其他程式占用

    public static bool Open(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose(); return true; }
        catch (Win32Exception) { return false; } // 沒有可用的預設瀏覽器
    }
}
