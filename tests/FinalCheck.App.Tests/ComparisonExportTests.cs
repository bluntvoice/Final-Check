using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FinalCheck.App.ViewModels;
using FinalCheck.App.Views;
using FinalCheck.Core.Comparisons;

namespace FinalCheck.App.Tests;

[Collection("AvaloniaHeadless")]
public sealed class ComparisonExportTests
{
    private static readonly string[] ConflictActions = ["取消修改成果导出", "自动重命名修改成果", "覆盖同名修改成果"];

    private sealed class ExportService : IComparisonExportService
    {
        public List<ComparisonExportRequest> Requests { get; } = [];
        public string? SuggestDirectory(ComparisonFile current) => null;
        public string Describe(ComparisonExportData data, bool markdown) =>
            (markdown ? "# " : "") + data.Scope + " " + string.Join(",", data.Rows.Select(r => r.Change.ChangeId));
        public Task<ComparisonExportResult> ExportAsync(ComparisonExportRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(request.Choice == ExportConflictChoice.Ask
                ? new ComparisonExportResult(ComparisonExportStatus.Conflict, "同名文件", request.Destination, "hash")
                : new ComparisonExportResult(ComparisonExportStatus.Completed, "成功", request.Destination));
        }
    }

    private static ComparisonResultsViewModel Workspace(ExportService service)
    {
        var punctuation = ComparisonResultsTests.Change("punctuation") with
        {
            BaselineText = "甲，方", CurrentText = "甲,方", DifferenceSpans = [new(DifferenceOperation.Replace, 1, 1, 1, 1, "，", ",")]
        };
        var result = ComparisonResultsTests.Result(ComparisonResultsTests.Change(), punctuation,
            ComparisonResultsTests.Change("ignored"), ComparisonResultsTests.Change("two", ComparisonChangeKind.ParagraphInsert)
                with { CurrentText = "交付", BaselineText = "" });
        return new(result with
        {
            Record = result.Record with
            {
                IgnoreRules = new(Punctuation: true),
                ReviewStates = new Dictionary<string, ComparisonReviewState>(result.Record.ReviewStates)
                    { ["ignored"] = ComparisonReviewState.Ignored, ["two"] = ComparisonReviewState.Confirmed }
            },
            Result = result.Result with { Groups = [new("g", punctuation.Kind, "", "", ["one", "punctuation", "ignored"])] }
        }, export: service);
    }

    [Fact]
    public async Task PreviewCopyAndSaveFollowVisibleMembersAndPreserveRawRecord()
    {
        var service = new ExportService();
        var model = Workspace(service);
        var original = model.Outcome;
        model.ToggleExportCommand.Execute(null);
        Assert.Equal("current-修改清单.xlsx", model.ExportPath);
        Assert.Contains("请选择本地目录", model.ExportMessage);
        Assert.Equal("All one,punctuation,ignored,two", model.Description);
        model.ExportScopeIndex = 1;
        Assert.Equal("Filtered one,two", model.Description);
        model.ShowAllDifferences = true;
        Assert.Equal("Filtered one,punctuation,two", model.Description);
        model.StatusFilter = "已忽略";
        Assert.Equal("Filtered ignored", model.Description);
        model.StatusFilter = "全部";
        model.TypeFilter = "新增";
        Assert.Equal("Filtered two", model.Description);
        model.SearchText = "付款";
        Assert.Equal("Filtered ", model.Description);
        model.TypeFilter = "全部类型";
        model.ExportFormatIndex = 1;
        Assert.Equal("current-修改说明.md", model.ExportPath);
        Assert.Equal("# Filtered one", model.Description);
        string? copied = null;
        await model.CopyDescriptionAsync(text => { copied = text; return Task.CompletedTask; });
        Assert.Equal(model.Description, copied); Assert.Contains("已复制", model.CopyMessage);
        await model.CopyDescriptionAsync(_ => throw new IOException("private details"));
        Assert.Contains("不可用", model.CopyMessage); Assert.DoesNotContain("private", model.CopyMessage);
        await model.SaveExportCommand.ExecuteAsync(null);
        var report = Assert.Single(service.Requests).Data;
        Assert.Equal("one", Assert.Single(report.Rows).Change.ChangeId);
        Assert.Contains("付款", report.Filters); Assert.Contains("未应用", report.IgnoreRules);
        Assert.True(model.ExportConflict);
        model.ExportPath = "custom.md";
        Assert.False(model.ExportConflict);
        await model.OverwriteExportCommand.ExecuteAsync(null);
        Assert.Single(service.Requests);
        model.ExportFormatIndex = 2;
        Assert.Equal("custom.txt", model.ExportPath);
        model.ExportScopeIndex = 0;
        await model.SaveExportCommand.ExecuteAsync(null);
        Assert.Equal(original.Result.Changes, service.Requests.Last().Data.Rows.Select(r => r.Change));
        Assert.Same(original, model.Outcome);
        Assert.Equal(ComparisonReviewState.Ignored, original.Record.ReviewStates["ignored"]);
    }

    [Fact]
    public async Task PartiallyHiddenFormattingKeepsIdentityAndAllRestoresFullEvidence()
    {
        var service = new ExportService();
        var raw = ComparisonResultsTests.Change(kind: ComparisonChangeKind.CharacterFormatChange) with
        {
            DifferenceSpans = [],
            FormatDifference = new(FormatDifferenceScope.Character, "p0", "p0",
                [new("Font.EastAsia", "宋体", "仿宋"), new("Bold", "False", "True")])
        };
        var result = ComparisonResultsTests.Result(raw);
        var model = new ComparisonResultsViewModel(result with
        {
            Record = result.Record with { IgnoreRules = new(FormatProperties: ["Character.Font.EastAsia"]) }
        }, export: service);
        model.ToggleExportCommand.Execute(null);
        model.ExportScopeIndex = 1;
        await model.SaveExportCommand.ExecuteAsync(null);
        var filtered = Assert.Single(service.Requests[0].Data.Rows);
        Assert.Equal(raw.ChangeId, filtered.Change.ChangeId);
        Assert.Equal("粗体：否 → 是", filtered.Formats);
        Assert.Contains("Character.Font.EastAsia", service.Requests[0].Data.IgnoreRules);
        model.ExportScopeIndex = 0;
        Assert.False(model.ExportConflict);
        await model.SaveExportCommand.ExecuteAsync(null);
        var all = Assert.Single(service.Requests[1].Data.Rows);
        Assert.Same(raw, all.Change);
        Assert.Contains("中文字体：宋体 → 仿宋", all.Formats);
        Assert.Contains("粗体：否 → 是", all.Formats);
        Assert.Equal(2, raw.FormatDifference.Properties.Count);
    }

    [Fact]
    public async Task MinimumWindowAllowsSelectionClipboardAndAllConflictActions()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(ComparisonExportTests).Assembly);
        await session.Dispatch(async () =>
        {
            var service = new ExportService();
            var model = Workspace(service);
            var window = new MainWindow { Width = 840, Height = 520, DataContext = new MainViewModel { Results = model, SelectedPage = "results" } };
            void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
            T Reach<T>(string name) where T : Control
            {
                Layout();
                var control = window.GetVisualDescendants().OfType<T>().Single(c => AutomationProperties.GetName(c) == name);
                Assert.True(control.IsEffectivelyVisible && control.IsEffectivelyEnabled, name);
                control.BringIntoView(); Layout();
                var viewport = control.GetVisualAncestors().OfType<ScrollViewer>().First();
                var point = control.TranslatePoint(default, viewport)!.Value;
                Assert.True(control.Bounds.Width > 0 && control.Bounds.Height > 0);
                Assert.InRange(point.X, -1, viewport.Bounds.Width - control.Bounds.Width + 1);
                Assert.InRange(point.Y, -1, viewport.Bounds.Height - control.Bounds.Height + 1);
                return control;
            }
            void Click(string name) => Reach<Button>(name).Command!.Execute(null);
            try
            {
                window.Show();
                Click("展开修改说明与导出");
                Reach<ComboBox>("修改项导出范围").SelectedIndex = 1;
                Reach<ComboBox>("修改成果文件格式").SelectedIndex = 1;
                Reach<TextBox>("修改成果完整保存路径");
                Reach<Button>("选择修改成果保存目录");
                Assert.Equal("# Filtered one,two", model.Description);
                Assert.Equal(model.Description, Reach<TextBox>("本地文字修改说明").Text);
                var copy = Reach<Button>("一键复制修改说明");
                copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Layout();
                Assert.Equal(model.Description, await window.Clipboard!.TryGetTextAsync());
                Assert.Contains("已复制", model.CopyMessage);
                foreach (var action in ConflictActions)
                {
                    Click("保存修改成果到文件");
                    Assert.True(model.ExportConflict);
                    Click(action);
                    Assert.False(model.ExportConflict);
                }
                Assert.Equal([ExportConflictChoice.Ask, ExportConflictChoice.Ask, ExportConflictChoice.Rename,
                    ExportConflictChoice.Ask, ExportConflictChoice.Overwrite], service.Requests.Select(r => r.Choice));
                Assert.Equal("hash", service.Requests.Last().ConflictSha256);
                Click("收起导出面板并返回审阅");
                Assert.True(model.ReadingMode);
            }
            finally { window.Close(); Layout(); }
        }, CancellationToken.None);
    }

    [Fact]
    public void ViewsContainNoHardCodedHexColors()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "FinalCheck.sln"))) directory = directory.Parent;
        Assert.NotNull(directory);
        var files = Directory.GetFiles(Path.Combine(directory.FullName, "src", "FinalCheck.App", "Views"), "*", SearchOption.AllDirectories);
        Assert.NotEmpty(files);
        foreach (var file in files)
            Assert.DoesNotMatch(@"#(?:[0-9a-fA-F]{3,4}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})\b", File.ReadAllText(file, System.Text.Encoding.UTF8));
    }
}
