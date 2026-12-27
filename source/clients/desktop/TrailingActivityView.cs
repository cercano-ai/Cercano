using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Cercano.Desktop;

/// <summary>
/// Terminal trailing working line under the main transcript tail
/// (chat_view.go renderTrailingActivity). Draws itself directly, so a tick
/// only repaints this control: rows are never measured or re-laid out, and the
/// line is not hit-testable, so selection and scrolling are unaffected.
/// The 50 ms ticker exists only while the line is actually shown; a one-shot
/// wake covers the 500 ms quiet threshold during live text. Idle → no timer.
/// </summary>
internal sealed class TrailingActivityView : Control
{
    internal const double LineHeight = 22;
    private const double FontSize = 13;
    private static readonly Typeface Face = new("Menlo, Consolas, monospace");
    private readonly DispatcherTimer ticker = new(DispatcherPriority.Render) { Interval = TurnActivity.TickInterval };
    private readonly DispatcherTimer wake = new(DispatcherPriority.Background);
    private TurnActivity? activity;
    private bool attached;
    // Ancestors watched for IsVisible flips (task pane / settings hide the chat pane).
    private readonly List<Visual> watched = new();

    public TrailingActivityView()
    {
        IsHitTestVisible = false;
        Focusable = false;
        Margin = new(24, 0);
        ticker.Tick += (_, _) => Tick();
        wake.Tick += (_, _) =>
        {
            wake.Stop();
            Evaluate();
        };
    }

    internal TurnActivity? Activity
    {
        get => activity;
        set
        {
            if (ReferenceEquals(activity, value)) return;
            if (activity != null) activity.Changed -= Evaluate;
            activity = value;
            if (activity != null) activity.Changed += Evaluate;
            Evaluate();
        }
    }

    internal bool TickerRunning => ticker.IsEnabled;
    internal bool WakePending => wake.IsEnabled;
    /// Whether the line is drawn now (between phases on a visible transcript).
    internal bool Shown { get; private set; }
    internal long Ticks { get; private set; }
    internal TurnActivity.Frame? LastFrame { get; private set; }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        attached = true;
        foreach (var ancestor in this.GetVisualAncestors())
        {
            ancestor.PropertyChanged += AncestorChanged;
            watched.Add(ancestor);
        }
        Evaluate();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        attached = false;
        foreach (var ancestor in watched) ancestor.PropertyChanged -= AncestorChanged;
        watched.Clear();
        Evaluate();
        base.OnDetachedFromVisualTree(e);
    }

    private void AncestorChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty) Dispatcher.UIThread.Post(Evaluate, DispatcherPriority.Background);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty) Evaluate();
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsFinite(availableSize.Width) ? availableSize.Width : 0, LineHeight);

    private void Tick()
    {
        Ticks++;
        Evaluate();
    }

    /// Recomputes visibility and the clocks it needs. Cheap; safe to call often.
    internal void Evaluate()
    {
        var now = activity?.Now ?? DateTimeOffset.UtcNow;
        var live = attached && IsEffectivelyVisible && activity is { Active: true };
        var shown = live && activity!.IsBetweenPhases(now);
        if (shown != Shown || shown) InvalidateVisual();
        Shown = shown;
        if (shown) { if (!ticker.IsEnabled) ticker.Start(); }
        else ticker.Stop();
        if (!shown) LastFrame = null;

        if (live && !shown && activity!.QuietWake(now) is { } delay)
        {
            wake.Stop();
            wake.Interval = delay;
            wake.Start();
        }
        else wake.Stop();
    }

    public override void Render(DrawingContext context)
    {
        if (!Shown || activity == null) return;
        var frame = activity.Compose(activity.Now, Color("ActivityBase", "#bdf000"), Color("ActivityPeak", "#ffffff"),
            Color("SpinnerBase", "#ea8212"), Color("SpinnerPeak", "#ffb84d"));
        LastFrame = frame;
        var text = frame.Glyph + " " + frame.Line;
        var formatted = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Face, FontSize,
            new SolidColorBrush(frame.GlyphColor))
        {
            MaxTextWidth = Math.Max(1, Bounds.Width), MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis,
        };
        // Per-rune sweep colors, mapped to UTF-16 offsets after "glyph + space".
        var offset = frame.Glyph.Length + 1;
        var col = 0;
        foreach (var rune in frame.Line.EnumerateRunes())
        {
            formatted.SetForegroundBrush(new SolidColorBrush(frame.LineColors[col++]), offset, rune.Utf16SequenceLength);
            offset += rune.Utf16SequenceLength;
        }
        context.DrawText(formatted, new Point(0, Math.Max(0, (Bounds.Height - formatted.Height) / 2)));
    }

    private Color Color(string key, string fallback) =>
        this.TryFindResource(key, ActualThemeVariant, out var value) && value is ISolidColorBrush brush
            ? brush.Color
            : Avalonia.Media.Color.Parse(fallback);
}
