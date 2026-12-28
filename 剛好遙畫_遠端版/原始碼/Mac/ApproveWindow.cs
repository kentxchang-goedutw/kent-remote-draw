using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace RemoteControl;

/// <summary>詢問是否允許新的平板操作這台電腦。</summary>
sealed class ApproveWindow : Window
{
    public ApproveWindow(string address, Action<bool> answer)
    {
        Title = "剛好遙畫遠端版";
        Topmost = true;
        CanResize = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Brush.Parse("#EAF6FF");

        var theme = (ControlTheme)Avalonia.Application.Current!.FindResource("Btn")!;
        // 不設預設按鈕,避免打字時剛好按到 Enter
        var allow = new Button { Theme = theme, Content = "允許", Width = 120, Height = 40 };
        var deny = new Button { Theme = theme, Content = "拒絕", Width = 120, Height = 40, IsCancel = true };
        allow.Classes.Add("primary");
        allow.Click += (_, _) => { answer(true); Close(); };
        deny.Click += (_, _) => Close();
        Closed += (_, _) => answer(false); // 已經回答過時沒有作用

        var title = new TextBlock { Text = "有平板要操作這台電腦", FontSize = 20 };
        title.Classes.Add("bold");
        Content = new StackPanel
        {
            Margin = new(28, 22, 28, 24),
            Children =
            {
                title,
                new TextBlock { Text = $"來源：{address}\n代碼和密碼都正確。不是您本人的話，請按「拒絕」並更換密碼。", Margin = new(0, 10, 0, 18), LineHeight = 24 },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, HorizontalAlignment = HorizontalAlignment.Right, Children = { allow, deny } },
            },
        };
        Opened += (_, _) => Mac.Activate();
    }
}
