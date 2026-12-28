using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

namespace RemoteControl;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture =
            CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.CurrentUICulture = new CultureInfo("zh-TW");

        // 同時只能執行一份
        Directory.CreateDirectory(Settings.Folder);
        FileStream instance;
        try { instance = new FileStream(Path.Combine(Settings.Folder, "running.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return; }

        using (instance)
            AppBuilder.Configure<App>().UsePlatformDetect()
                .With(new MacOSPlatformOptions { DisableDefaultApplicationMenuItems = true })
                .StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);
    }
}

sealed partial class App : Application
{
    MainWindow? _main;
    PosixSignalRegistration? _terminate;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        SetAppMenu();
    }

    /// <summary>螢幕上方的程式選單。要在介面啟動前設定,否則會變成 Avalonia 的預設選單。</summary>
    void SetAppMenu()
    {
        static NativeMenuItem Item(string text, Action action, KeyGesture? gesture = null)
        {
            var item = new NativeMenuItem(text) { Gesture = gesture };
            item.Click += (_, _) => action();
            return item;
        }
        NativeMenu.SetMenu(this, new NativeMenu
        {
            Item("顯示視窗", () => _main?.ShowWindow()),
            Item("檢查 Mac 權限…", () => _main?.ShowPermissions()),
            new NativeMenuItemSeparator(),
            Item("隱藏剛好遙畫遠端版", Mac.Hide, new KeyGesture(Key.H, KeyModifiers.Meta)),
            new NativeMenuItemSeparator(),
            Item("結束剛好遙畫遠端版", () => _main?.Quit(), new KeyGesture(Key.Q, KeyModifiers.Meta)),
        });
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = _main = new MainWindow();
            _terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, signal =>
            {
                signal.Cancel = true; // 先放開按住的按鍵再結束
                Dispatcher.UIThread.Post(_main.Quit);
            });
            desktop.ShutdownRequested += (_, _) => _main.PrepareToExit(); // 登出或關機時不要攔住
            if (TryGetFeature(typeof(IActivatableLifetime)) is IActivatableLifetime activatable)
                activatable.Activated += (_, e) => { if (e.Kind == ActivationKind.Reopen) _main.ShowWindow(); }; // 按 Dock 的圖示
        }
        base.OnFrameworkInitializationCompleted();
    }
}
