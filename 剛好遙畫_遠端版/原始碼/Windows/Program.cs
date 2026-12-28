using System.Windows;

namespace RemoteControl;

static class Program
{
    [STAThread]
    static void Main()
    {
        using var mutex = new Mutex(true, "RemoteDrawDirect", out bool isFirst);
        if (!isFirst)
        {
            MessageBox.Show("程式已經在執行中,請看右下角系統匣。", "剛好遙畫遠端版");
            return;
        }
        new Application { ShutdownMode = ShutdownMode.OnMainWindowClose }.Run(new MainWindow());
    }
}
