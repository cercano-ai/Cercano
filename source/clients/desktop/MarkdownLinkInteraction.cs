using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Cercano.Desktop;

// Links remain runs in one native selectable block. Only the link's laid-out
// characters, not the block's empty space or neighboring text, are interactive.
internal sealed class MarkdownLinkInteraction
{
    private readonly record struct LinkRange(int Start, int End, MarkdownLink Link);
    private sealed record Press(IPointer Pointer, MarkdownLink Link, Point Position, int Caret);

    private readonly SelectableTextBlock text;
    private readonly TranscriptRow row;
    private readonly List<LinkRange> links = [];
    private MarkdownLink? hovered;
    private Press? press;

    public MarkdownLinkInteraction(SelectableTextBlock text, TranscriptRow row, IReadOnlyList<MarkdownRun> runs)
    {
        this.text = text;
        this.row = row;
        int offset = 0;
        foreach (var run in runs)
        {
            var end = offset + run.Text.Length;
            if (end > offset && run.InteractiveLink is { } link) links.Add(new(offset, end, link));
            offset = end;
        }
        // Observe gestures before SelectableTextBlock updates its selection or releases
        // capture. Don't handle these events: focus, drag, and native copy still work.
        text.AddHandler(InputElement.PointerPressedEvent, OnLinkPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        text.AddHandler(InputElement.PointerMovedEvent, OnLinkMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        text.AddHandler(InputElement.PointerReleasedEvent, OnLinkReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        text.PointerCaptureLost += (_, e) => { if (press?.Pointer == e.Pointer) press = null; };
        text.PointerExited += (_, _) => Hover(null);
        text.ContextRequested += OnLinkContextRequested;
        text.DetachedFromVisualTree += (_, _) => { press = null; Hover(null); };
    }

    private MarkdownLink? LinkAt(Point point)
    {
        if (!new Rect(text.Bounds.Size).Contains(point)) return null;
        var hit = text.TextLayout.HitTestPoint(point);
        if (!hit.IsInside) return null;
        // A caret on the trailing half of the last glyph is already at the next
        // text offset, but the pointer is still on this glyph.
        int index = hit.CharacterHit.FirstCharacterIndex;
        foreach (var range in links)
            if (index >= range.Start && index < range.End) return range.Link;
        return null;
    }

    private MarkdownLink? LinkAt(PointerEventArgs e) =>
        TopLevel.GetTopLevel(text) is { } top && ReferenceEquals(top.InputHitTest(e.GetPosition(top)), text)
            ? LinkAt(e.GetPosition(text)) : null;

    private void Hover(MarkdownLink? link)
    {
        if (ReferenceEquals(hovered, link)) return;
        hovered = link;
        ToolTip.SetIsOpen(text, false);
        ToolTip.SetTip(text, link?.Target);
        if (link == null) text.ClearValue(InputElement.CursorProperty);
        else text.Cursor = new Cursor(StandardCursorType.Hand);
    }

    private void OnLinkPressed(object? sender, PointerPressedEventArgs e)
    {
        press = null;
        if (e.ClickCount != 1 || (e.KeyModifiers & KeyModifiers.Shift) != 0 ||
            e.GetCurrentPoint(text).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed ||
            LinkAt(e) is not { } link) return;
        var point = e.GetPosition(text);
        press = new(e.Pointer, link, point, text.TextLayout.HitTestPoint(point).TextPosition);
    }

    private bool Moved(Press start, Point point) =>
        Math.Abs(point.X - start.Position.X) >= 4 || Math.Abs(point.Y - start.Position.Y) >= 4 ||
        text.TextLayout.HitTestPoint(point).TextPosition != start.Caret;

    private void OnLinkMoved(object? sender, PointerEventArgs e)
    {
        var link = LinkAt(e);
        if (press is { } start && start.Pointer == e.Pointer &&
            (!ReferenceEquals(start.Link, link) || Moved(start, e.GetPosition(text)))) press = null;
        Hover(e.GetCurrentPoint(text).Properties.IsLeftButtonPressed ? null : link);
    }

    private void OnLinkReleased(object? sender, PointerReleasedEventArgs e)
    {
        var link = LinkAt(e);
        Hover(link);
        if (press is not { } start || start.Pointer != e.Pointer) return;
        press = null;
        if (e.InitialPressMouseButton != MouseButton.Left || link == null || !ReferenceEquals(start.Link, link) ||
            Moved(start, e.GetPosition(text))) return;
        // Let native release and transcript selection finish before preview changes layout.
        Dispatcher.UIThread.Post(async () =>
        {
            if (text.IsAttachedToVisualTree() && TopLevel.GetTopLevel(text) is { DataContext: WorkspaceViewModel vm })
                await vm.OpenMarkdownLinkAsync(row, link.Target);
        });
    }

    private void OnLinkContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (!e.TryGetPosition(text, out var point) || LinkAt(point) is not { } link ||
            TopLevel.GetTopLevel(text)?.Clipboard is not { } clipboard) return;
        var copyLink = new MenuItem { Header = "Copy link" };
        copyLink.Click += async (_, _) => await clipboard.SetTextAsync(link.Target);
        var menu = new ContextMenu { Placement = PlacementMode.Pointer };
        if (text.SelectionStart != text.SelectionEnd)
        {
            var copyText = new MenuItem { Header = "Copy" };
            copyText.Click += (_, _) => text.Copy();
            menu.Items.Add(copyText);
        }
        menu.Items.Add(copyLink);
        Hover(null);
        menu.Open(text);
        e.Handled = true;
    }
}
