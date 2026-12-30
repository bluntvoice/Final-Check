using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using FinalCheck.App.ViewModels;
using FinalCheck.App.Views;
using FinalCheck.Core.Documents;

namespace FinalCheck.App.Tests;

[Collection("AvaloniaHeadless")]
public sealed class ThemeAndLayoutHeadlessTests
{
    private static HeadlessUnitTestSession Session =>
        HeadlessUnitTestSession.GetOrStartForAssembly(typeof(ComparisonWorkspaceHeadlessTests).Assembly);

    private static readonly string[] RequiredTokens =
    [
        "SurfaceWorkspaceBrush", "SurfaceSidebarBrush", "SurfacePanelBrush", "SurfaceSubtleBrush",
        "TextPrimaryBrush", "TextSecondaryBrush", "TextMutedBrush", "BrandPrimaryBrush",
        "AccentFillBrush", "AccentFillHoverBrush", "AccentFillPressedBrush", "AccentOnFillBrush",
        "StateHoverBrush", "StateSelectedBrush", "BorderSeparatorBrush", "BorderControlBrush",
        "BorderFocusBrush", "StatusSuccessTextBrush", "StatusSuccessBgBrush",
        "StatusWarningTextBrush", "StatusWarningBgBrush", "StatusErrorTextBrush", "StatusErrorBgBrush",
        "DiffAddedTextBrush", "DiffAddedBgBrush", "DiffRemovedTextBrush", "DiffRemovedBgBrush",
        "DiffChangedTextBrush", "DiffChangedBgBrush", "TargetHighlightBgBrush", "TableCellBorderBrush",
    ];

    [Fact]
    public async Task AllDesignTokensResolveDistinctlyInLightAndDarkThemes()
    {
        await Session.Dispatch(() =>
        {
            var app = Application.Current!;
            foreach (var key in RequiredTokens)
            {
                Assert.True(app.TryFindResource(key, ThemeVariant.Light, out var lightObj), $"Missing Light token: {key}");
                Assert.True(app.TryFindResource(key, ThemeVariant.Dark, out var darkObj), $"Missing Dark token: {key}");
                Assert.IsAssignableFrom<ISolidColorBrush>(lightObj);
                Assert.IsAssignableFrom<ISolidColorBrush>(darkObj);
            }

            var lightBg = Assert.IsAssignableFrom<ISolidColorBrush>(app.FindResource(ThemeVariant.Light, "SurfaceWorkspaceBrush"));
            var darkBg = Assert.IsAssignableFrom<ISolidColorBrush>(app.FindResource(ThemeVariant.Dark, "SurfaceWorkspaceBrush"));
            Assert.NotEqual(lightBg.Color, darkBg.Color);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task MainWindowSupportsThemeSwitchingNavigationActiveStateAndTargetSizes()
    {
        await Session.Dispatch(() =>
        {
            var vm = new MainViewModel();
            var window = new MainWindow { DataContext = vm };
            try
            {
                window.Show();
                Assert.Equal(1200, window.Width);
                Assert.Equal(800, window.Height);
                Assert.Equal(840, window.MinWidth);
                Assert.Equal(520, window.MinHeight);

                foreach (var (w, h) in new[] { (1200d, 800d), (960d, 620d), (840d, 520d) })
                {
                    window.Width = w;
                    window.Height = h;
                    window.UpdateLayout();
                    var sidebar = window.FindControl<Border>("Sidebar");
                    Assert.NotNull(sidebar);
                    Assert.True(sidebar!.Bounds.Width > 0);
                }

                vm.ThemeIndex = 1; // Light
                window.UpdateLayout();
                Assert.Equal(ThemeVariant.Light, Application.Current!.RequestedThemeVariant);
                Assert.Equal(ThemeVariant.Light, window.ActualThemeVariant);

                vm.ThemeIndex = 2; // Dark
                window.UpdateLayout();
                Assert.Equal(ThemeVariant.Dark, Application.Current!.RequestedThemeVariant);
                Assert.Equal(ThemeVariant.Dark, window.ActualThemeVariant);

                vm.NavigateCommand.Execute("compare");
                window.UpdateLayout();
                Assert.True(vm.IsSetup);
                var activeNavButtons = window.GetVisualDescendants().OfType<Button>()
                    .Where(b => b.Classes.Contains("nav-item") && b.Classes.Contains("active")).ToArray();
                Assert.Single(activeNavButtons);

                var styledButtons = window.GetVisualDescendants().OfType<Button>()
                    .Where(b => b.Classes.Contains("primary") || b.Classes.Contains("secondary") ||
                                b.Classes.Contains("danger") || b.Classes.Contains("nav-item")).ToArray();
                Assert.NotEmpty(styledButtons);
                foreach (var button in styledButtons)
                {
                    Assert.Equal(Avalonia.Layout.VerticalAlignment.Center, button.VerticalContentAlignment);
                }
            }
            finally
            {
                vm.ThemeIndex = 0;
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task DiffTextBlockAndSnapshotPreviewAdaptToDarkTheme()
    {
        await Session.Dispatch(() =>
        {
            var diff = new DiffTextBlock
            {
                Baseline = false,
                Segments = [new DiffSegment("原文不变", false), new DiffSegment("新增条款", true)],
            };
            var preview = new SnapshotPreviewBlock
            {
                Baseline = false,
                Block = new PreviewBlock("p1", "第 1 段", ["p1"], [
                    new PreviewCell("p1", 0, 1, [
                        new PreviewParagraph("p1", ["p1"], [
                            new PreviewSegment("深色下应可读", CharacterFormatSnapshot.Empty with { Color = "000000" }, false),
                            new PreviewSegment("新增高亮", CharacterFormatSnapshot.Empty, true),
                        ], "left"),
                    ]),
                ], false),
            };

            var window = new Window
            {
                Width = 960,
                Height = 620,
                RequestedThemeVariant = ThemeVariant.Light,
                Content = new StackPanel { Children = { diff, preview } },
            };
            try
            {
                window.Show();
                window.UpdateLayout();

                var lightDiffRuns = diff.Inlines!.OfType<Run>().ToArray();
                Assert.Equal(2, lightDiffRuns.Length);
                var lightTextColor = Assert.IsAssignableFrom<ISolidColorBrush>(lightDiffRuns[0].Foreground).Color;
                var lightAddedBg = Assert.IsAssignableFrom<ISolidColorBrush>(lightDiffRuns[1].Background).Color;

                window.RequestedThemeVariant = ThemeVariant.Dark;
                window.UpdateLayout();

                var darkDiffRuns = diff.Inlines!.OfType<Run>().ToArray();
                var darkTextColor = Assert.IsAssignableFrom<ISolidColorBrush>(darkDiffRuns[0].Foreground).Color;
                var darkAddedBg = Assert.IsAssignableFrom<ISolidColorBrush>(darkDiffRuns[1].Background).Color;
                Assert.NotEqual(lightTextColor, darkTextColor);
                Assert.NotEqual(lightAddedBg, darkAddedBg);

                var darkPreviewRuns = preview.GetVisualDescendants().OfType<TextBlock>()
                    .SelectMany(tb => tb.Inlines?.OfType<Run>() ?? []).ToArray();
                Assert.Equal(2, darkPreviewRuns.Length);
                var darkRunColor = Assert.IsAssignableFrom<ISolidColorBrush>(darkPreviewRuns[0].Foreground).Color;
                // Authored pure black ink (#000000) must fall back to legible light text on dark panel surface.
                Assert.NotEqual(Colors.Black, darkRunColor);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }
}
