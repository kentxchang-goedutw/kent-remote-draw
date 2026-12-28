using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace RemoteControl;

/// <summary>詢問是否允許新的平板操作這台電腦。</summary>
sealed class ApproveWindow : Window
{
    public ApproveWindow(string address, Action<bool> answer)
    {
        Title = "剛好遙畫遠端版";
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Color.FromRgb(0xEA, 0xF6, 0xFF));
        FontFamily = new FontFamily("Segoe UI, Microsoft JhengHei UI");
        FontSize = 15;

        // 不設預設按鈕,避免打字時剛好按到 Enter
        var allow = new Button { Content = "允許", Width = 120, Height = 40, Margin = new Thickness(0, 0, 12, 0) };
        var deny = new Button { Content = "拒絕", Width = 120, Height = 40, IsCancel = true };
        allow.Click += (_, _) => { answer(true); Close(); };
        deny.Click += (_, _) => Close();
        Closed += (_, _) => answer(false); // 已經回答過時沒有作用

        Content = new StackPanel
        {
            Margin = new Thickness(28, 22, 28, 24),
            Children =
            {
                new TextBlock { Text = "有平板要操作這台電腦", FontSize = 20, FontWeight = FontWeights.Bold },
                new TextBlock { Text = $"來源:{address}\n代碼和密碼都正確。不是您本人的話,請按「拒絕」並更換密碼。", Margin = new Thickness(0, 10, 0, 18), LineHeight = 24 },
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { allow, deny } },
            },
        };
    }
}
