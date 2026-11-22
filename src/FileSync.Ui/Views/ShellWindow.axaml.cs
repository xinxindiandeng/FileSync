using Avalonia;
using Avalonia.Controls;
using FileSync.Ui.Core.ViewModels;

namespace FileSync.Ui.Views;

/// <summary>外壳窗口。业务都在 ViewModel，代码后置只留窗口行为。</summary>
public partial class ShellWindow : Window
{
    public ShellWindow()
    {
        InitializeComponent();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        // 关闭按钮默认只是隐藏到托盘；退出必须走托盘"退出界面"。
        // 用户可在设置里关掉"关闭到托盘"恢复传统行为。
        if (Application.Current is App app
            && !app.IsExiting
            && DataContext is ShellViewModel { CloseToTray: true })
        {
            e.Cancel = true;
            Hide();
            return;
        }

        base.OnClosing(e);
    }
}
