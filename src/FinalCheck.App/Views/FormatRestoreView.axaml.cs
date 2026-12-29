using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using FinalCheck.App.ViewModels;

namespace FinalCheck.App.Views;

public partial class FormatRestoreView : UserControl
{
    public FormatRestoreView()
    {
        InitializeComponent();
        RestorePlanList.PropertyChanged += (_, e) =>
        {
            if (e.Property != ItemsControl.ItemsSourceProperty) return;
            RestoreHeader.ScrollToHome();
            if (RestorePlanList.ItemCount > 0) RestorePlanList.ScrollIntoView(0);
        };
        RestoreHeader.ScrollChanged += (_, e) =>
        {
            if (e.ExtentDelta.Y != 0 && DataContext is FormatRestoreViewModel model &&
                (model.HasPendingAction || model.IsChoosingExport || model.IsExecuting || model.HasResult))
                RestoreHeader.ScrollToHome();
        };
        SizeChanged += (_, _) => RestoreHeader.MaxHeight = Math.Clamp(Bounds.Height * 0.45, 60, 190);
    }

    private async void PickExportFolder(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not FormatRestoreViewModel { IsChoosingExport: true, IsBusy: false } model ||
            TopLevel.GetTopLevel(this) is not { } top) return;
        try
        {
            var folder = Path.GetDirectoryName(model.ExportPath);
            var selected = await top.StorageProvider.OpenFolderPickerAsync(new()
            {
                Title = "选择 DOCX 导出目录", AllowMultiple = false,
                SuggestedStartLocation = folder is not null && Path.IsPathFullyQualified(folder)
                    ? await top.StorageProvider.TryGetFolderFromPathAsync(folder) : null,
            });
            if (model.IsChoosingExport && !model.IsBusy && selected.Count > 0 && selected[0].TryGetLocalPath() is { } path)
                model.ExportPath = Path.Combine(path, Path.GetFileName(model.ExportPath));
        }
        catch (Exception) { model.ResultMessage = "目录选择失败，请手动填写完整导出路径。"; }
    }
}
