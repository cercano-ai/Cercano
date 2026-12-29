using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Cercano.Desktop;

// A paint-only sibling of the chat button. Ticks never change the row's layout,
// accessible label, hit targets, or attention/selection layers.
internal sealed class SidebarWorkingGlyph : Control
{
    private static readonly Typeface Face = new("Menlo, Consolas, monospace");
    private readonly DispatcherTimer ticker = new(DispatcherPriority.Render) { Interval = TurnActivity.TickInterval };
    private readonly List<Visual> ancestors = [];
    private SidebarEntry? entry;
    private Window? window;

    public SidebarWorkingGlyph()
    {
        IsVisible = false;
        IsHitTestVisible = false;
        Focusable = false;
        ticker.Tick += (_, _) => InvalidateVisual();
    }

    internal bool TickerRunning => ticker.IsEnabled;
    internal (string Glyph, Color Color)? LastFrame { get; private set; }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        window = e.Root as Window;
        foreach (var ancestor in this.GetVisualAncestors())
        {
            ancestor.PropertyChanged += AncestorChanged;
            ancestors.Add(ancestor);
        }
        WatchEntry(DataContext as SidebarEntry);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        foreach (var ancestor in ancestors) ancestor.PropertyChanged -= AncestorChanged;
        ancestors.Clear();
        window = null;
        WatchEntry(null);
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (ancestors.Count != 0) WatchEntry(DataContext as SidebarEntry);
    }

    private void WatchEntry(SidebarEntry? value)
    {
        if (entry != null) entry.Model.WorkingChatChanged -= WorkingChatChanged;
        entry = value is { Chat: not null } ? value : null;
        if (entry != null) entry.Model.WorkingChatChanged += WorkingChatChanged;
        UpdateWorking();
    }

    private void WorkingChatChanged(string id)
    {
        if (entry?.Chat?.Id == id) UpdateWorking();
    }

    private void UpdateWorking()
    {
        IsVisible = entry is { Chat: { } chat } && entry.Model.IsChatWorking(chat.Id);
        UpdateTicker();
    }

    private void AncestorChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        // Let Avalonia propagate ancestor visibility before looking at the effective value.
        if (e.Property == IsVisibleProperty || e.Property == Window.WindowStateProperty)
            Dispatcher.UIThread.Post(UpdateTicker, DispatcherPriority.Background);
    }

    private void UpdateTicker()
    {
        if (entry != null && IsEffectivelyVisible && window?.WindowState != WindowState.Minimized)
        {
            if (!ticker.IsEnabled) ticker.Start();
            InvalidateVisual();
        }
        else
        {
            ticker.Stop();
            LastFrame = null;
        }
    }

    public override void Render(DrawingContext context)
    {
        if (!TickerRunning || entry == null) return;
        var now = entry.Model.TurnClock?.Invoke() ?? DateTimeOffset.UtcNow;
        var glyph = TurnActivity.GlyphAt(now);
        var color = TurnActivity.SpinnerColorAt(SpinnerColor("SpinnerBase", 0xea8212),
            SpinnerColor("SpinnerPeak", 0xffb84d), TurnActivity.PulseAt(now));
        LastFrame = (glyph, color);
        var text = new FormattedText(glyph, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Face, 12,
            new SolidColorBrush(color));
        context.DrawText(text, new Point((Bounds.Width - text.Width) / 2, (Bounds.Height - text.Height) / 2));
    }

    private Color SpinnerColor(string key, uint rgb) =>
        this.TryFindResource(key, ActualThemeVariant, out var value) && value is ISolidColorBrush brush
            ? brush.Color : Color.FromUInt32(0xff000000 | rgb);
}
