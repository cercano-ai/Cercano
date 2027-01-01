using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data.Converters;

namespace Cercano.Desktop;

// Lays out the footer groups in one row that never exceeds the bar. Groups are
// measured at their natural width, so a label change always reaches this panel,
// and are narrowed on arrange, where their text ellipsizes.
//  - No Floor: rigid, always shown at full width (Review approval).
//  - Floor, Rank 0: the elastic group (status); it takes what the others leave.
//  - Floor and/or Rank above 0: optional; the highest ranks give up their place
//    first when the floors no longer fit. Collapsed names every such group.
public sealed class FooterGrid : Grid
{
    public static readonly AttachedProperty<double> FloorProperty =
        AvaloniaProperty.RegisterAttached<FooterGrid, Control, double>("Floor", double.NaN);
    public static readonly AttachedProperty<int> RankProperty =
        AvaloniaProperty.RegisterAttached<FooterGrid, Control, int>("Rank");
    public static readonly DirectProperty<FooterGrid, string> CollapsedProperty =
        AvaloniaProperty.RegisterDirect<FooterGrid, string>(nameof(Collapsed), grid => grid.Collapsed);

    private string collapsed = "";

    static FooterGrid() => AffectsParentMeasure<FooterGrid>(FloorProperty, RankProperty);

    public static double GetFloor(Control control) => control.GetValue(FloorProperty);
    public static void SetFloor(Control control, double value) => control.SetValue(FloorProperty, value);
    public static int GetRank(Control control) => control.GetValue(RankProperty);
    public static void SetRank(Control control, int value) => control.SetValue(RankProperty, value);

    public string Collapsed
    {
        get => collapsed;
        private set => SetAndRaise(CollapsedProperty, ref collapsed, value);
    }

    // A value above its explanation; only the explanation while there is no value.
    public static IValueConverter WithNote { get; } = new FuncValueConverter<string?, string?, string?>(
        (value, note) => string.IsNullOrEmpty(value) ? note : value + "\n" + note);

    // The status text, followed by the groups that have no room.
    public static IMultiValueConverter Lines { get; } = new FuncMultiValueConverter<string?, string>(
        values => string.Join("\n", values.Where(value => !string.IsNullOrEmpty(value))));

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = 0, height = 0;
        foreach (var child in Children)
        {
            child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
            width += child.DesiredSize.Width;
            height = Math.Max(height, child.DesiredSize.Height);
        }
        return new Size(Math.Min(width, availableSize.Width), height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var groups = Children.Where(child => child.IsVisible).ToList();
        var elastic = groups.FirstOrDefault(child => GetRank(child) == 0 && !double.IsNaN(GetFloor(child)));
        var room = finalSize.Width - groups.Where(child => GetRank(child) == 0).Sum(Least);

        var shown = new List<Control>();
        var floors = 0d;
        foreach (var child in groups.Where(child => GetRank(child) > 0).OrderBy(GetRank))
        {
            if (floors + Least(child) > room) continue;
            floors += Least(child);
            shown.Add(child);
        }
        var shares = Share(shown.Select(child => child.DesiredSize.Width).ToArray(),
            shown.Select(Least).ToArray(), room);
        var widths = shown.Zip(shares).ToDictionary(pair => pair.First, pair => pair.Second);
        foreach (var child in groups.Where(child => GetRank(child) == 0 && child != elastic))
            widths[child] = child.DesiredSize.Width;
        if (elastic != null) widths[elastic] = Math.Max(0, finalSize.Width - widths.Values.Sum());

        var x = 0d;
        foreach (var child in groups)
        {
            if (widths.TryGetValue(child, out var width))
            {
                child.Arrange(new Rect(x, 0, width, finalSize.Height));
                x += width;
            }
            // Out of the clipped bar, but still in the automation tree.
            else child.Arrange(new Rect(-100_000, 0, 0, finalSize.Height));
        }
        Collapsed = string.Join("\n", groups.Where(child => !widths.ContainsKey(child))
            .Select(AutomationProperties.GetName).Where(name => !string.IsNullOrEmpty(name)));
        return finalSize;
    }

    private static double Least(Control child)
    {
        var floor = GetFloor(child);
        var natural = child.DesiredSize.Width;
        return double.IsNaN(floor) ? natural : Math.Min(natural, floor + child.Margin.Left + child.Margin.Right);
    }

    // Splits room by weight; items that need less than their share keep their
    // natural width and leave the rest to the longer ones.
    internal static double[] Share(double[] natural, double[] weights, double room)
    {
        var widths = new double[natural.Length];
        var open = Enumerable.Range(0, natural.Length).ToList();
        while (open.Count > 0)
        {
            var total = open.Sum(i => weights[i]);
            var scale = total > 0 ? Math.Max(0, room) / total : 0;
            var fits = open.Where(i => natural[i] <= weights[i] * scale).ToList();
            if (fits.Count == 0)
            {
                foreach (var i in open) widths[i] = Math.Floor(weights[i] * scale);
                break;
            }
            foreach (var i in fits)
            {
                widths[i] = natural[i];
                room -= natural[i];
                open.Remove(i);
            }
        }
        return widths;
    }
}

// The model chips: one row whose longest chips narrow first.
public sealed class FooterChips : Panel
{
    private const double Spacing = 6;

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = Math.Max(0, Children.Count - 1) * Spacing, height = 0;
        foreach (var child in Children)
        {
            child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
            width += child.DesiredSize.Width;
            height = Math.Max(height, child.DesiredSize.Height);
        }
        return new Size(Math.Min(width, availableSize.Width), height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var widths = FooterGrid.Share(Children.Select(child => child.DesiredSize.Width).ToArray(),
            Children.Select(_ => 1d).ToArray(), finalSize.Width - Math.Max(0, Children.Count - 1) * Spacing);
        var x = 0d;
        for (var i = 0; i < Children.Count; i++)
        {
            Children[i].Arrange(new Rect(x, 0, widths[i], finalSize.Height));
            x += widths[i] + Spacing;
        }
        return finalSize;
    }
}
