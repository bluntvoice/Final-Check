using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using System.ComponentModel;
using FinalCheck.App.ViewModels;
using FinalCheck.Core.Storage;

namespace FinalCheck.App.Views;

public partial class StorageSettingsView : UserControl
{
    private StorageSettingsViewModel? observed;
    public StorageSettingsView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Observe();
        AttachedToVisualTree += (_, _) => Observe();
        DetachedFromVisualTree += (_, _) => { if (observed is not null) observed.PropertyChanged -= ModelChanged; observed = null; };
    }
    private void Observe()
    {
        if (observed is not null) observed.PropertyChanged -= ModelChanged;
        observed = DataContext as StorageSettingsViewModel;
        if (observed is not null) observed.PropertyChanged += ModelChanged;
    }
    private void ModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(StorageSettingsViewModel.BackupMessage) && !string.IsNullOrWhiteSpace(observed?.BackupMessage))
            Dispatcher.UIThread.Post(() => BackupStatus.BringIntoView(), DispatcherPriority.Loaded);
        if (e.PropertyName == nameof(StorageSettingsViewModel.ShowConfirmation) && observed?.ShowConfirmation == true)
            Dispatcher.UIThread.Post(() => { if (observed?.ShowConfirmation == true) MigrationConfirmation.BringIntoView(); }, DispatcherPriority.Loaded);
        if (e.PropertyName == nameof(StorageSettingsViewModel.Message) && !string.IsNullOrWhiteSpace(observed?.Message))
            Dispatcher.UIThread.Post(() => MigrationMessage.BringIntoView(), DispatcherPriority.Loaded);
    }

    private static readonly FilePickerFileType BackupType = new("Final Check 备份") { Patterns = ["*.fcbackup.zip"] };

    private async void SaveBackup(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not StorageSettingsViewModel { CanEdit: true } model || TopLevel.GetTopLevel(this) is not { } top) return;
        try
        {
            using var file = await top.StorageProvider.SaveFilePickerAsync(new()
            {
                Title = "导出软件数据备份", SuggestedFileName = BackupExportRequest.SuggestedName,
                DefaultExtension = "fcbackup.zip", FileTypeChoices = [BackupType], ShowOverwritePrompt = false
            });
            if (file is null || !model.CanEdit) return;
            if (file.TryGetLocalPath() is { } path) await model.ExportBackupAsync(path);
            else model.BackupPickerFailed("请选择本地备份文件。");
        }
        catch (Exception ex) { model.BackupPickerFailed(ex.Message); }
    }

    private async void PickBackup(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not StorageSettingsViewModel { CanEdit: true } model || TopLevel.GetTopLevel(this) is not { } top) return;
        try
        {
            var files = await top.StorageProvider.OpenFilePickerAsync(new()
            {
                Title = "选择备份并检查", AllowMultiple = false, FileTypeFilter = [BackupType]
            });
            using var file = files.Count > 0 ? files[0] : null;
            if (file is null || !model.CanEdit) return;
            if (file.TryGetLocalPath() is { } path) await model.InspectBackupAsync(path);
            else model.BackupPickerFailed("请选择本地备份文件。");
        }
        catch (Exception ex) { model.BackupPickerFailed(ex.Message); }
    }

    private async void PickFolder(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not StorageSettingsViewModel { CanEdit: true } model || TopLevel.GetTopLevel(this) is not { } top) return;
        try
        {
            var selected = await top.StorageProvider.OpenFolderPickerAsync(new() { Title = "选择新的空数据文件夹", AllowMultiple = false });
            if (selected.Count > 0 && model.CanEdit && selected[0].TryGetLocalPath() is { } path) model.TargetPath = path;
        }
        catch (Exception) { model.Message = "文件夹选择器打开失败，可以在输入框填写完整数据路径。"; }
    }
}
