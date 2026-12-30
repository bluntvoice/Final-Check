using Avalonia.Controls;
using FinalCheck.App.ViewModels;

namespace FinalCheck.App.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        SizeChanged += (_, e) => Sidebar.Width = e.NewSize.Width < 1000 ? 156 : 196;
        Closing += (_, e) =>
        {
            if (DataContext is MainViewModel { About.IsDownloading: true } downloading)
            {
                e.Cancel = true;
                downloading.About.Message = "请先取消下载或等待更新完成，再关闭窗口。";
                return;
            }
            if (DataContext is MainViewModel { Results.Restore.IsExecuting: true } restoring)
            {
                e.Cancel = true;
                restoring.Results.Restore.Message = "格式恢复正在执行，请等待完成或请求取消后再关闭。提交时会完成一致性写入。";
                return;
            }
            if (DataContext is MainViewModel { Storage.BlocksNavigation: true } model)
            {
                e.Cancel = true;
                if (model.Storage.IsMigrating) model.Storage.Message = "数据位置正在更改，请等待完成或请求取消后再关闭。提交时会完成安全切换。";
            }
        };
    }
}
