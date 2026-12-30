using Avalonia.Controls;
using Avalonia;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using System.ComponentModel;
using FinalCheck.App.ViewModels;

namespace FinalCheck.App.Views;

public partial class ComparisonResultsView : UserControl
{
    private (bool StackedContext, bool DetailsBelow, bool ShortWindow)? layout;
    private ComparisonResultsViewModel? model;
    public ComparisonResultsView()
    {
        InitializeComponent(); SizeChanged += (_, _) => ArrangeWorkspace();
        WorkspaceViewport.SizeChanged += (_, _) => ArrangeWorkspace();
        DataContextChanged += (_, _) => Rebind();
        ContextBaselineArea.DataContextChanged += (_, _) => ContextBaselineArea.Offset = new Vector();
        ContextCurrentArea.DataContextChanged += (_, _) => ContextCurrentArea.Offset = new Vector();
    }
    private async void CopyReport(object? sender, RoutedEventArgs e)
    {
        if (model is { } current)
            await current.CopyDescriptionAsync(text => TopLevel.GetTopLevel(this)?.Clipboard?.SetTextAsync(text)
                ?? throw new InvalidOperationException("Clipboard unavailable."));
    }

    private async void PickReportFolder(object? sender, RoutedEventArgs e)
    {
        if (model is not { ExportOpen: true, Exporting: false } current || TopLevel.GetTopLevel(this) is not { } top) return;
        try
        {
            var folders = await top.StorageProvider.OpenFolderPickerAsync(new() { Title = "选择修改成果保存目录", AllowMultiple = false });
            if (model != current || !current.ExportOpen || current.Exporting || folders.Count == 0) return;
            if (folders[0].TryGetLocalPath() is { } path)
                current.ExportPath = Path.Combine(path, Path.GetFileName(current.ExportPath));
            else current.ExportMessage = "请选择本地目录。";
        }
        catch (Exception) { current.ExportMessage = "无法选择目录，请手动填写完整路径。"; }
    }

    private void Rebind()
    {
        if (model is not null) model.PropertyChanged -= ModelChanged;
        model = DataContext as ComparisonResultsViewModel;
        if (model is not null) model.PropertyChanged += ModelChanged;
        layout = null;
        ArrangeWorkspace();
    }
    private void ModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ComparisonResultsViewModel.ExportOpen) or nameof(ComparisonResultsViewModel.ExportConflict))
            ExportViewport.ScrollToHome();
        if (e.PropertyName == nameof(ComparisonResultsViewModel.FullDocumentMode))
        {
            WorkspaceViewport.Offset = new Vector();
            ArrangeWorkspace();
        }
        else if (e.PropertyName == nameof(ComparisonResultsViewModel.SelectedChange) && model?.ContextMode == true)
            WorkspaceViewport.Offset = new Vector();
    }
    private void ArrangeWorkspace()
    {
        var stackedContext = Bounds.Width < 1200;
        var detailsBelow = Bounds.Width < 800 || model?.FullDocumentMode == true && Bounds.Width < 1200;
        var shortWindow = Bounds.Height < 540;
        // Keep a finite content height: an unconstrained star grid would collapse its context rows
        // or disable the full document's virtualization inside the outer scroll viewer.
        Workspace.Height = detailsBelow ? Math.Max(560, WorkspaceViewport.Bounds.Height) : double.NaN;
        if (layout == (stackedContext, detailsBelow, shortWindow)) return;
        layout = (stackedContext, detailsBelow, shortWindow);
        SummaryViewport.MaxHeight = shortWindow ? 150 : double.PositiveInfinity;
        WorkspaceViewport.VerticalScrollBarVisibility = detailsBelow ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        // Ordinary desktop widths keep actions beside the contexts; only truly narrow windows stack details below.
        Workspace.ColumnDefinitions = new ColumnDefinitions(detailsBelow ? "*" : $"*,12,{(stackedContext ? 260 : 290)}");
        Workspace.RowDefinitions = new RowDefinitions(detailsBelow ? "3*,8,2*" : "*");
        Grid.SetColumn(DetailArea, detailsBelow ? 0 : 2); Grid.SetRow(DetailArea, detailsBelow ? 2 : 0);
        ContextWorkspace.ColumnDefinitions = new ColumnDefinitions(stackedContext ? "*" : "*,8,*");
        ContextWorkspace.RowDefinitions = new RowDefinitions(stackedContext ? "*,8,*" : "*");
        Grid.SetColumn(ContextCurrentArea, stackedContext ? 0 : 2); Grid.SetRow(ContextCurrentArea, stackedContext ? 2 : 0);
    }
}
