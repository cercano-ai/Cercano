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
    private readonly bool mainChat;
    private readonly Heights heights = new();
    internal ChatBannerView? Banner { get; }
    private double bannerHeight;
    // Only row zero can have a negative inset: its top is below the viewport
    // origin while part or all of the visual header is showing.
    private int first;
    private TranscriptRow? anchorRow; // identity of Shown[first], kept across regrouping
    private double inset;
    private double width;
    // Terminal trailing working line; one reserved line under the tail while a turn is open.
    private readonly TrailingActivityView trailer = new();
    private bool trailerPlaced;
    internal TrailingActivityView Trailer => trailer;
    private double TrailerHeight => Rows.Activity != null ? TrailingActivityView.LineHeight : 0;

    public static readonly DirectProperty<TranscriptControl, bool> FollowingProperty =
        AvaloniaProperty.RegisterDirect<TranscriptControl, bool>(nameof(Following), control => control.Following,
            unsetValue: true);

    private bool following = true;
    public TranscriptRows Rows { get; }
    public bool Following => following;
    public (string Id, double Inset)? Anchor => Following ? null : (Shown[first].Id, inset);
    // Rows as displayed: contiguous tool rows fold into summary rows.
    internal TranscriptPresentation Shown => Rows.Display;
    public int RealizedCount => realized.Count;
    public long ViewsCreated { get; private set; }
    public long RowMeasures { get; private set; }
    public long ViewUpdates { get; private set; }

    public TranscriptControl() : this(new TranscriptRows()) { }

    public TranscriptControl(TranscriptRows rows) : this(rows, false) { }

    internal TranscriptControl(TranscriptRows rows, bool mainChat, Func<TimeSpan>? bannerElapsed = null)
    {
        this.mainChat = mainChat;
        Rows = rows;
        ClipToBounds = true;
        if (mainChat)
        {
            var epoch = System.Diagnostics.Stopwatch.GetTimestamp();
            Banner = new ChatBannerView(bannerElapsed ?? (() => System.Diagnostics.Stopwatch.GetElapsedTime(epoch)),
                ChatBanner.BuildVersion);
            Children.Add(Banner);
        }
        SyncTrailer();
        Rows.ActivityChanged += () =>
        {
            SyncTrailer();
            InvalidateMeasure();
        };
        Rows.Inserted += prepended =>
        {
            if (prepended > 0) heights.Clear();
            Reanchor();
            TryRestoreBookmark();
            InvalidateMeasure();
        };
        Rows.Regrouped += () =>
        {
            heights.Clear();
            Reanchor();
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

    // The trailer is a child only while a turn is open: idle transcripts hold
    // exactly their realized rows, and detaching stops its timers.
    private void SyncTrailer()
    {
        trailer.Activity = Rows.Activity;
        var wanted = Rows.Activity != null;
        if (wanted && !Children.Contains(trailer)) Children.Add(trailer);
        else if (!wanted) Children.Remove(trailer);
    }

    // Display indices shift when rows are inserted or groups fold; the anchor row does not.
    private void Reanchor()
    {
        if (anchorRow == null) return;
        var index = Shown.IndexFor(anchorRow);
        if (index >= 0) first = index;
        else first = Math.Clamp(first, 0, Math.Max(0, Shown.Count - 1));
        anchorRow = Shown.Count == 0 ? null : Shown[first];
        if (first > 0) inset = Math.Max(0, inset);
    }

    private void TryRestoreBookmark()
    {
        // Until the target arrives, follow the tail without replacing the saved target.
        if (!Following || Rows.ScrollBookmark is not { } bookmark) return;
        var index = Shown.IndexOfId(bookmark.Id);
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
        if (index < 0 || index >= Shown.Count) throw new ArgumentOutOfRangeException(nameof(index));
        var rowInset = Math.Max(0, pixelsIntoRow);
        Rows.ScrollBookmark = (Shown[index].Id, rowInset);
        SetAnchor(index, rowInset);
        InvalidateMeasure();
    }

    /// <summary>Scrolls to a source row, or to the summary row of the folded group holding it.</summary>
    public void ScrollToRow(TranscriptRow row, double pixelsIntoRow = 0)
    {
        var index = Shown.IndexFor(row);
        if (index < 0) throw new ArgumentException("Row is not in this transcript", nameof(row));
        ScrollToRow(index, pixelsIntoRow);
    }

    private void SetAnchor(int index, double rowInset)
    {
        first = index;
        anchorRow = Shown[index];
        inset = index == 0 && Banner != null ? rowInset : Math.Max(0, rowInset);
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
            if (publishing || Shown.Count == 0 || value.Y == Offset.Y) return;
            var y = Math.Max(0, value.Y);
            if (y >= Extent.Height - Viewport.Height) JumpToLatest();
            else
            {
                var rowY = y - bannerHeight;
                int lo = 0, hi = Shown.Count;
                while (hi - lo > 1)
                {
                    int mid = (lo + hi) / 2;
                    if (heights.Top(mid) <= rowY) lo = mid;
                    else hi = mid;
                }
                var rowInset = rowY - heights.Top(lo);
                Rows.ScrollBookmark = (Shown[lo].Id, rowInset);
                SetAnchor(lo, rowInset);
                InvalidateMeasure();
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
        var previousBannerHeight = bannerHeight;
        Banner?.Measure(new(width, double.PositiveInfinity));
        bannerHeight = Banner?.DesiredSize.Height ?? 0;
        if (!Following && first == 0 && inset < 0 && previousBannerHeight > 0)
            inset = Math.Clamp(inset + previousBannerHeight - bannerHeight, -bannerHeight, 0);
        var stale = realized.Keys.ToHashSet();
        layout.Clear();
        var shown = Shown;
        shown.Ensure();
        Control MeasureRow(int index)
        {
            var row = shown[index];
            stale.Remove(row);
            if (!realized.TryGetValue(row, out var view))
            {
                view = new TranscriptTemplate(row, mainChat);
                realized.Add(row, view);
                Children.Add(view);
                ViewsCreated++;
            }
            // Reapplied every pass: regrouping can move a reused view into or out of a group.
            view.SetGroupIndent(shown.IsExpandedMember(row));
            // Likewise for turn continuity: an assistant row after tools drops its repeated header.
            view.SetContinuation(shown.IsContinuation(row));
            var before = view.Measures;
            view.Measure(new(width, double.PositiveInfinity));
            RowMeasures += view.Measures - before;
            heights.Set(index, view.DesiredSize.Height);
            return view;
        }

        // Fill forward from the identity anchor, or backward from the tail. Backfill
        // when a resize or an estimated scrollbar jump would leave blank space.
        var height = availableSize.Height;
        var tail = TrailerHeight;
        trailerPlaced = false;
        if (shown.Count > 0 && height > 0)
        {
            if (Following) first = shown.Count;
            double start = Following ? 0 : -Math.Max(-bannerHeight, inset);
            double bottom = start;
            for (int i = first; i < shown.Count && bottom < height; i++)
            {
                var view = MeasureRow(i);
                if (i == first) start = bottom = -Math.Clamp(inset, -bannerHeight, Math.Max(0, view.DesiredSize.Height - 1));
                layout.Add(view);
                bottom += view.DesiredSize.Height;
            }
            // The trailer follows the last row; it only counts when that row was reached.
            if (!Following && tail > 0 && first + layout.Count == shown.Count && bottom < height)
            {
                trailerPlaced = true;
                bottom += tail;
            }
            double top = Following ? height - tail : start + Math.Max(0, height - bottom);
            if (Following) trailerPlaced = tail > 0;
            while (top > 0 && first > 0)
            {
                var view = MeasureRow(--first);
                top -= view.DesiredSize.Height;
                layout.Insert(0, view);
            }
            inset = first == 0 ? Math.Max(-bannerHeight, -top) : Math.Max(0, -top);
        }
        else if (shown.Count == 0) inset = -bannerHeight;
        anchorRow = first < shown.Count ? shown[first] : null;
        foreach (var row in stale)
        {
            Children.Remove(realized[row]);
            realized.Remove(row);
        }
        Viewport = availableSize;
        if (tail > 0) trailer.Measure(new(width, tail));
        Extent = new(width, Math.Max(height, bannerHeight + heights.Top(shown.Count) + tail));
        published = new(0, shown.Count == 0 ? 0 : bannerHeight + heights.Top(first) + inset);
        publishing = true;
        try { RaiseScrollInvalidated(EventArgs.Empty); }
        finally { publishing = false; }
        return availableSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double y = -inset;
        if (Banner is { } banner)
        {
            var visible = first == 0 && y > 0 && y - bannerHeight < finalSize.Height && finalSize.Height > 0;
            banner.Arrange(visible ? new Rect(0, y - bannerHeight, finalSize.Width, bannerHeight) : default);
            banner.SetInViewport(visible);
        }
        foreach (var view in layout)
        {
            view.Arrange(new(0, y, finalSize.Width, view.DesiredSize.Height));
            y += view.DesiredSize.Height;
        }
        // Off-screen (zero height) when no turn is open or the tail is scrolled away.
        if (Rows.Activity != null)
            trailer.Arrange(trailerPlaced ? new Rect(0, y, finalSize.Width, TrailerHeight) : new Rect(0, finalSize.Height, finalSize.Width, 0));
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
