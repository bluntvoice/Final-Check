using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.VisualTree;
using FinalCheck.App.ViewModels;

namespace FinalCheck.App.Views;

public sealed class DiffTextBlock : TextBlock
{
    public static readonly StyledProperty<IReadOnlyList<DiffSegment>?> SegmentsProperty = AvaloniaProperty.Register<DiffTextBlock, IReadOnlyList<DiffSegment>?>(nameof(Segments));
    public static readonly StyledProperty<bool> BaselineProperty = AvaloniaProperty.Register<DiffTextBlock, bool>(nameof(Baseline));
    public IReadOnlyList<DiffSegment>? Segments { get => GetValue(SegmentsProperty); set => SetValue(SegmentsProperty, value); }
    public bool Baseline { get => GetValue(BaselineProperty); set => SetValue(BaselineProperty, value); }

    public DiffTextBlock()
    {
        FontSize = 15;
        LineHeight = 24;
        AttachedToVisualTree += (_, _) => RefreshRuns();
        ActualThemeVariantChanged += (_, _) => RefreshRuns();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SegmentsProperty || change.Property == BaselineProperty) RefreshRuns();
    }

    private void RefreshRuns()
    {
        if (!this.IsAttachedToVisualTree()) return;
        var colors = new DocumentBrushes(this, Baseline);
        Inlines ??= [];
        Inlines.Clear();
        foreach (var segment in Segments ?? [])
            Inlines.Add(new Run(segment.Text)
            {
                Background = segment.Changed ? colors.DiffBackground : null,
                Foreground = segment.Changed ? colors.DiffText : colors.Text,
                FontWeight = segment.Changed ? FontWeight.SemiBold : FontWeight.Normal,
            });
    }
}

// Resolve once per realized block, never per run or for the entire frozen document.
internal sealed class DocumentBrushes(Control control, bool baseline)
{
    public ISolidColorBrush Text { get; } = Resolve(control, "TextPrimaryBrush");
    public ISolidColorBrush DiffText { get; } = Resolve(control, baseline ? "DiffRemovedTextBrush" : "DiffAddedTextBrush");
    public ISolidColorBrush DiffBackground { get; } = Resolve(control, baseline ? "DiffRemovedBgBrush" : "DiffAddedBgBrush");

    public static ISolidColorBrush Resolve(Control control, string key) =>
        control.FindResource(control.ActualThemeVariant, key) as ISolidColorBrush
        ?? throw new InvalidOperationException($"Missing document brush: {key}");
}
