using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.VisualTree;
using FinalCheck.App.ViewModels;

namespace FinalCheck.App.Views;

/// <summary>Creates native content only for realized virtualized rows. Never opens a source DOCX.</summary>
public sealed class SnapshotPreviewBlock : ContentControl
{
    public static readonly StyledProperty<PreviewBlock?> BlockProperty = AvaloniaProperty.Register<SnapshotPreviewBlock, PreviewBlock?>(nameof(Block));
    public static readonly StyledProperty<bool> BaselineProperty = AvaloniaProperty.Register<SnapshotPreviewBlock, bool>(nameof(Baseline));
    public static readonly StyledProperty<string?> TargetNodeIdProperty = AvaloniaProperty.Register<SnapshotPreviewBlock, string?>(nameof(TargetNodeId));
    public PreviewBlock? Block { get => GetValue(BlockProperty); set => SetValue(BlockProperty, value); }
    public bool Baseline { get => GetValue(BaselineProperty); set => SetValue(BaselineProperty, value); }
    public string? TargetNodeId { get => GetValue(TargetNodeIdProperty); set => SetValue(TargetNodeIdProperty, value); }
    public SnapshotPreviewBlock()
    {
        HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        AttachedToVisualTree += (_, _) => RefreshContent();
        ActualThemeVariantChanged += (_, _) => RefreshContent();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != BlockProperty && change.Property != BaselineProperty && change.Property != TargetNodeIdProperty) return;
        RefreshContent();
    }

    private void RefreshContent()
    {
        if (!this.IsAttachedToVisualTree()) return;
        if (Block is not { } block) { Content = null; return; }
        var colors = new DocumentBrushes(this, Baseline);
        var panel = DocumentBrushes.Resolve(this, "SurfacePanelBrush");
        var target = DocumentBrushes.Resolve(this, "TargetHighlightBgBrush");
        var separator = DocumentBrushes.Resolve(this, "TableCellBorderBrush");
        var outer = new StackPanel { Spacing = 4, Margin = new Thickness(8) };
        outer.Children.Add(new TextBlock { Text = block.Label, FontSize = 12, Foreground = DocumentBrushes.Resolve(this, "TextMutedBrush") });
        var grid = new Grid(); var width = block.Cells.Count == 0 ? 1 : block.Cells.Max(c => (long)c.Column + c.Span);
        if (width > 64 || block.Cells.Any(c => c.Column < 0))
        {
            outer.Children.Add(new TextBlock { Text = "复杂表格行以文本展示（非原排版）", Foreground = DocumentBrushes.Resolve(this, "StatusWarningTextBrush"), TextWrapping = TextWrapping.Wrap });
            outer.Children.Add(new TextBlock { FontSize = 15, LineHeight = 24, Foreground = colors.Text, Text = string.Join("\n", block.Cells.Select(c => $"第 {c.Column + 1L} 列：" +
                string.Join("\n", c.Paragraphs.Select(p => string.Concat(p.Segments.Select(s => s.Text)))))), TextWrapping = TextWrapping.Wrap });
            Content = outer; return;
        }
        var count = (int)width;
        for (var i = 0; i < count; i++) grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        foreach (var cell in block.Cells)
        {
            var located = TargetNodeId is not null && (cell.NodeId == TargetNodeId ||
                cell.Paragraphs.Any(p => p.NodeIds.Contains(TargetNodeId, StringComparer.Ordinal)));
            var surface = located ? target : panel;
            var paragraphs = new StackPanel { Spacing = 8 };
            foreach (var paragraph in cell.Paragraphs)
            {
                var text = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 15, LineHeight = 24, MinHeight = 24,
                    TextAlignment = paragraph.Alignment switch { "center" => TextAlignment.Center, "right" => TextAlignment.Right, _ => TextAlignment.Left } };
                text.Inlines ??= [];
                foreach (var segment in paragraph.Segments)
                {
                    var format = segment.Format;
                    var size = format.FontSizeHalfPoints is int points ? Math.Clamp(points * 2d / 3, 6, 96) : 15;
                    text.LineHeight = Math.Max(text.LineHeight, size * 1.6);
                    var (foreground, background) = segment.Changed
                        ? (colors.DiffText, colors.DiffBackground)
                        : ReadableColors(format.Color, format.Highlight, surface, colors.Text);
                    var inline = new Run(segment.Text) { FontWeight = format.Bold == true ? FontWeight.Bold : FontWeight.Normal,
                        FontStyle = format.Italic == true ? FontStyle.Italic : FontStyle.Normal,
                        FontSize = size, Foreground = foreground, Background = background };
                    var font = segment.Text.Any(c => c >= '\u2e80') ? format.Fonts.EastAsia : format.Fonts.Ascii ?? format.Fonts.HighAnsi;
                    if (!string.IsNullOrWhiteSpace(font)) inline.FontFamily = new FontFamily(font);
                    if (format.Underline is not (null or "none")) inline.TextDecorations = TextDecorations.Underline;
                    if (format.Strike == true) inline.TextDecorations = new TextDecorationCollection((inline.TextDecorations ?? []).Concat(TextDecorations.Strikethrough));
                    text.Inlines.Add(inline);
                }
                paragraphs.Children.Add(text);
            }
            var border = new Border { Child = paragraphs, Padding = new Thickness(block.IsTable ? 8 : 0),
                Background = surface, BorderThickness = new Thickness(block.IsTable ? 1 : 0), BorderBrush = separator };
            Grid.SetColumn(border, cell.Column); Grid.SetColumnSpan(border, cell.Span); grid.Children.Add(border);
        }
        outer.Children.Add(grid); Content = outer;
    }

    private static (ISolidColorBrush Foreground, ISolidColorBrush? Background) ReadableColors(
        string? color, string? highlight, ISolidColorBrush surface, ISolidColorBrush text)
    {
        // Preserve authored ink and highlighting when legible together. Never change the snapshot.
        var background = highlight is not (null or "none") && Color.TryParse(highlight, out var fill) && fill.A == 255
            ? new SolidColorBrush(fill) : null;
        var paper = background ?? surface;
        if (color is { Length: 6 } && Color.TryParse("#" + color, out var ink) && Contrast(ink, paper.Color) >= 4.5)
            return (new SolidColorBrush(ink), background);
        if (background is null || Contrast(text.Color, paper.Color) >= 4.5) return (text, background);
        return Contrast(surface.Color, paper.Color) >= 4.5 ? (surface, background) : (text, null);
    }

    private static double Contrast(Color a, Color b)
    {
        static double Linear(double channel) => channel <= 0.04045 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);
        static double Luminance(Color c) => 0.2126 * Linear(c.R / 255d) + 0.7152 * Linear(c.G / 255d) + 0.0722 * Linear(c.B / 255d);
        var first = Luminance(a);
        var second = Luminance(b);
        return (Math.Max(first, second) + 0.05) / (Math.Min(first, second) + 0.05);
    }
}
