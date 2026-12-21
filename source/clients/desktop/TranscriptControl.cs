using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;

namespace Cercano.Desktop;

/// <summary>Host directly in a ScrollViewer with horizontal scrolling disabled.</summary>
public sealed class TranscriptControl : Panel, ILogicalScrollable
{
    private readonly Dictionary<TranscriptRow, TranscriptTemplate> realized = new();
    private readonly List<Control> layout = new();
    private readonly Heights heights = new();
    private int first;
    private double inset;
    private double width;

    public static readonly DirectProperty<TranscriptControl, bool> FollowingProperty =
        AvaloniaProperty.RegisterDirect<TranscriptControl, bool>(nameof(Following), control => control.Following,
            unsetValue: true);

    private bool following = true;
    public TranscriptRows Rows { get; }
    public bool Following => following;
    public (string Id, double Inset)? Anchor => Following ? null : (Rows[first].Id, inset);
    public int RealizedCount => realized.Count;
    public long ViewsCreated { get; private set; }
    public long RowMeasures { get; private set; }
    public long ViewUpdates { get; private set; }

    public TranscriptControl() : this(new TranscriptRows()) { }

    public TranscriptControl(TranscriptRows rows)
    {
        Rows = rows;
        ClipToBounds = true;
        Rows.Inserted += prepended =>
        {
            if (prepended > 0)
            {
                if (Rows.Count > prepended) first += prepended;
                heights.Clear();
            }
            TryRestoreBookmark();
            InvalidateMeasure();
        };
        Rows.Updated += row =>
        {
            if (!realized.TryGetValue(row, out var view)) return;
            view.Update(row);
            ViewUpdates++;
            InvalidateMeasure();
        };
        TryRestoreBookmark();
    }

    private void TryRestoreBookmark()
    {
        // Until the target arrives, follow the tail without replacing the saved target.
        if (!Following || Rows.ScrollBookmark is not { } bookmark) return;
        var index = Rows.IndexOf(bookmark.Id);
        if (index >= 0) SetAnchor(index, bookmark.Inset);
    }

    public void JumpToLatest()
    {
        Rows.ScrollBookmark = null;
        SetAndRaise(FollowingProperty, ref following, true);
        InvalidateMeasure();
    }

    public void ScrollToRow(int index, double pixelsIntoRow = 0)
    {
        if (index < 0 || index >= Rows.Count) throw new ArgumentOutOfRangeException(nameof(index));
        var rowInset = Math.Max(0, pixelsIntoRow);
        Rows.ScrollBookmark = (Rows[index].Id, rowInset);
        SetAnchor(index, rowInset);
        InvalidateMeasure();
    }

    private void SetAnchor(int index, double rowInset)
    {
        first = index;
        inset = rowInset;
        SetAndRaise(FollowingProperty, ref following, false);
    }

    public Size Extent { get; private set; }
    public Size Viewport { get; private set; }
    // The presenter writes back the old offset before measuring the child.
    // Keep it separate from pending anchor changes until layout commits.
    private Vector published;
    private bool publishing;
    public Vector Offset
    {
        get => published;
        set
        {
            if (publishing || Rows.Count == 0 || value.Y == Offset.Y) return;
            var y = Math.Max(0, value.Y);
            if (y >= Extent.Height - Viewport.Height) JumpToLatest();
            else
            {
                int lo = 0, hi = Rows.Count;
                while (hi - lo > 1)
                {
                    int mid = (lo + hi) / 2;
                    if (heights.Top(mid) <= y) lo = mid;
                    else hi = mid;
                }
                ScrollToRow(lo, y - heights.Top(lo));
            }
        }
    }

    public bool CanHorizontallyScroll { get; set; }
    public bool CanVerticallyScroll { get; set; } = true;
    public bool IsLogicalScrollEnabled => true;
    public Size ScrollSize => new(0, 50);
    public Size PageScrollSize => Viewport;
    public event EventHandler? ScrollInvalidated;
    public void RaiseScrollInvalidated(EventArgs e) => ScrollInvalidated?.Invoke(this, e);
    public bool BringIntoView(Control target, Rect targetRect) => false;
    public Control? GetControlInDirection(NavigationDirection direction, Control? from) => null;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (!double.IsFinite(availableSize.Height) || !double.IsFinite(availableSize.Width))
            throw new InvalidOperationException("A transcript requires a bounded viewport.");
        if (width != availableSize.Width)
        {
            heights.Clear();
            width = availableSize.Width;
        }
        var stale = realized.Keys.ToHashSet();
        layout.Clear();
        Control MeasureRow(int index)
        {
            var row = Rows[index];
            stale.Remove(row);
            if (!realized.TryGetValue(row, out var view))
            {
                view = new TranscriptTemplate(row);
                realized.Add(row, view);
                Children.Add(view);
                ViewsCreated++;
            }
            var before = view.Measures;
            view.Measure(new(width, double.PositiveInfinity));
            RowMeasures += view.Measures - before;
            heights.Set(index, view.DesiredSize.Height);
            return view;
        }

        // Fill forward from the identity anchor, or backward from the tail. Backfill
        // when a resize or an estimated scrollbar jump would leave blank space.
        var height = availableSize.Height;
        if (Rows.Count > 0 && height > 0)
        {
            if (Following) first = Rows.Count;
            double start = Following ? 0 : -inset;
            double bottom = start;
            for (int i = first; i < Rows.Count && bottom < height; i++)
            {
                var view = MeasureRow(i);
                if (i == first) start = bottom = -Math.Min(inset, Math.Max(0, view.DesiredSize.Height - 1));
                layout.Add(view);
                bottom += view.DesiredSize.Height;
            }
            double top = Following ? height : start + Math.Max(0, height - bottom);
            while (top > 0 && first > 0)
            {
                var view = MeasureRow(--first);
                top -= view.DesiredSize.Height;
                layout.Insert(0, view);
            }
            inset = Math.Max(0, -top);
        }
        foreach (var row in stale)
        {
            Children.Remove(realized[row]);
            realized.Remove(row);
        }
        Viewport = availableSize;
        Extent = new(width, Math.Max(height, heights.Top(Rows.Count)));
        published = new(0, heights.Top(first) + inset);
        publishing = true;
        try { RaiseScrollInvalidated(EventArgs.Empty); }
        finally { publishing = false; }
        return availableSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double y = -inset;
        foreach (var view in layout)
        {
            view.Arrange(new(0, y, finalSize.Width, view.DesiredSize.Height));
            y += view.DesiredSize.Height;
        }
        return finalSize;
    }

    // Sparse Fenwick tree of corrections to the estimated row height. Unknown
    // heights affect the thumb, never the placement of rows within the viewport.
    private sealed class Heights
    {
        private const double Estimate = 100;
        private readonly Dictionary<int, double> sums = new();
        public void Clear() => sums.Clear();
        public double Top(int count)
        {
            double y = count * Estimate;
            for (int i = count; i > 0; i -= i & -i) y += sums.GetValueOrDefault(i);
            return y;
        }
        public void Set(int index, double height)
        {
            double delta = height - (Top(index + 1) - Top(index));
            if (delta == 0) return;
            for (int i = index + 1; i > 0; i += i & -i)
                sums[i] = sums.GetValueOrDefault(i) + delta;
        }
    }
}
