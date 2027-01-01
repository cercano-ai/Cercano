using Avalonia;
using Avalonia.Controls;

namespace Cercano.Desktop;

// The app header row: [left, Auto] [middle, *] [right, Auto]. A middle child marked Centered is
// centered on the whole top bar (this grid plus its Margin, which reserves the native window
// buttons), not on the space the side columns leave. It gets the widest width that stays centered
// without reaching either side, so a long title ellipsizes instead of shifting or overlapping.
public sealed class HeaderBar : Grid
{
    public static readonly AttachedProperty<bool> CenteredProperty =
        AvaloniaProperty.RegisterAttached<HeaderBar, Control, bool>("Centered");

    public static bool GetCentered(Control control) => control.GetValue(CenteredProperty);
    public static void SetCentered(Control control, bool value) => control.SetValue(CenteredProperty, value);

    protected override Size MeasureOverride(Size availableSize)
    {
        var size = base.MeasureOverride(availableSize);
        if (double.IsFinite(availableSize.Width))
            foreach (var child in CenteredChildren())
                child.Measure(new Size(CenteredWidth(availableSize.Width), availableSize.Height));
        return size;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var size = base.ArrangeOverride(finalSize);
        var room = CenteredWidth(finalSize.Width);
        var center = BarCenter(finalSize.Width);
        foreach (var child in CenteredChildren())
        {
            var width = Math.Min(child.DesiredSize.Width, room);
            child.Arrange(new Rect(center - width / 2, 0, width, finalSize.Height));
        }
        return size;
    }

    // The full bar's center line in this grid's coordinates.
    private double BarCenter(double width) => (width + Margin.Right - Margin.Left) / 2;

    private double CenteredWidth(double width)
    {
        double Side(int column) => Children.Where(c => c.IsVisible && GetColumn(c) == column)
            .Select(c => c.DesiredSize.Width).DefaultIfEmpty(0).Max();
        var center = BarCenter(width);
        return Math.Max(0, 2 * Math.Min(center - Side(0), width - Side(2) - center));
    }

    private IEnumerable<Control> CenteredChildren() =>
        Children.Where(c => GetColumn(c) == 1 && GetCentered(c));
}
