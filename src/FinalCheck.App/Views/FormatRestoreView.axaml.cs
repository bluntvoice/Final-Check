using Avalonia.Controls;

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
        SizeChanged += (_, _) => RestoreHeader.MaxHeight = Math.Clamp(Bounds.Height * 0.45, 60, 190);
    }
}
