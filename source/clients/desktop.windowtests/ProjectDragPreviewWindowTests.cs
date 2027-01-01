using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Drag preview for moving a sidebar chat onto a project header. Synthetic chats, in-memory
// store and an isolated HOME (the shared Fixture); no agent or user data.
public sealed partial class ProjectOrganizerWindowTests
{
    private static Border? Preview(Window window) =>
        OverlayLayer.GetOverlayLayer(window)?.Children.OfType<Border>()
            .SingleOrDefault(b => b.Classes.Contains(MainWindow.ProjectDragPreviewClass));

    private static Point BeginDrag(Window window, Control from, Point to)
    {
        var start = Center(window, from);
        window.MouseMove(start);
        window.MouseDown(start, MouseButton.Left);
        window.MouseMove(to, RawInputModifiers.LeftMouseButton);
        Settle(window);
        return start;
    }

    [AvaloniaFact]
    public async Task PreviewFollowsThePointerAfterTheThresholdAndDropStillMoves()
    {
        await using var f = await Fixture.StartAsync();
        var (window, model, store) = (f.Window, f.Model, f.Store);
        Click(f.Window, Header(f.Window, "Expand Unfiled"));
        var selected = model.Selected;
        var from = ChatButton(window, "Loose chat");
        var start = Center(window, from);
        window.MouseMove(start);
        window.MouseDown(start, MouseButton.Left);
        window.MouseMove(start + new Point(3, 3), RawInputModifiers.LeftMouseButton);
        Settle(window);
        Assert.Null(Preview(window)); // below the drag threshold nothing appears

        var header = Header(window, "Expand Empty");
        var overlay = OverlayLayer.GetOverlayLayer(window)!;
        var mid = start + new Point(30, -20);
        window.MouseMove(mid, RawInputModifiers.LeftMouseButton);
        Settle(window);
        var preview = Assert.IsType<Border>(Preview(window));
        var text = Assert.Single(preview.GetVisualDescendants().OfType<TextBlock>());
        Assert.Equal("Loose chat", text.Text); // the row's displayed label
        Assert.Equal(TextTrimming.CharacterEllipsis, text.TextTrimming);
        Assert.False(preview.IsHitTestVisible);
        Assert.NotNull(preview.Background);
        var offset = new Point(Canvas.GetLeft(preview), Canvas.GetTop(preview)) - window.TranslatePoint(mid, overlay)!.Value;
        Assert.True(offset.X > 0 && offset.Y > 0, $"offset {offset}");

        // It follows the pointer onto the header without stealing the hit test or the highlight.
        var end = Center(window, header);
        window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        Settle(window);
        Assert.Same(preview, Preview(window));
        var moved = new Point(Canvas.GetLeft(preview), Canvas.GetTop(preview)) - window.TranslatePoint(end, overlay)!.Value;
        Assert.Equal(offset, moved);
        Assert.Contains("project-drop-target", header.Classes);
        Assert.DoesNotContain(window.InputHitTest(end + offset + new Point(4, 4)) as Visual is { } hit
            ? hit.GetSelfAndVisualAncestors() : [], v => ReferenceEquals(v, preview));

        window.MouseUp(end, MouseButton.Left);
        Settle(window);
        Assert.Null(Preview(window));
        await WaitAsync(window, () => store.Applies == 1);
        Assert.Same(selected, model.Selected); // dragging never opens the chat
    }

    [AvaloniaFact]
    public async Task PreviewClearsOnEscapeCaptureLossAndWorkspaceSwitch()
    {
        await using var f = await Fixture.StartAsync();
        var (window, store) = (f.Window, f.Store);
        Click(f.Window, Header(f.Window, "Expand Unfiled"));
        IPointer? pointer = null;
        window.ChatList().AddHandler(InputElement.PointerMovedEvent, (_, e) => pointer = e.Pointer,
            Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);

        // Escape
        var start = BeginDrag(window, ChatButton(window, "Loose chat"), Center(window, ChatButton(window, "Loose chat")) + new Point(20, 20));
        Assert.NotNull(Preview(window));
        Press(window, PhysicalKey.Escape);
        Settle(window);
        Assert.Null(Preview(window));
        window.MouseUp(start, MouseButton.Left);

        // Capture loss
        start = BeginDrag(window, ChatButton(window, "Loose chat"), Center(window, ChatButton(window, "Loose chat")) + new Point(20, 20));
        Assert.NotNull(Preview(window));
        Assert.NotNull(pointer);
        pointer!.Capture(null);
        Settle(window);
        Assert.Null(Preview(window));
        window.MouseUp(start, MouseButton.Left);

        // Workspace switch (the window's model changes mid-drag)
        start = BeginDrag(window, ChatButton(window, "Loose chat"), Center(window, ChatButton(window, "Loose chat")) + new Point(20, 20));
        Assert.NotNull(Preview(window));
        var model = window.DataContext;
        window.DataContext = null;
        Settle(window);
        Assert.Null(Preview(window));
        window.DataContext = model;
        Settle(window);
        window.MouseUp(Center(window, Header(window, "Expand Empty")), MouseButton.Left);
        Settle(window);
        Assert.Null(Preview(window));
        Assert.Equal(0, store.Applies); // cancelled drags never move anything
    }

    [AvaloniaFact]
    public async Task PlainClickShowsNoPreviewAndLongTitlesEllipsize()
    {
        await using var f = await Fixture.StartAsync();
        var window = f.Window;
        Click(f.Window, Header(f.Window, "Expand Unfiled"));
        var row = ChatButton(window, "Loose chat");
        var start = BeginDrag(window, row, Center(window, row) + new Point(25, 25));
        var preview = Assert.IsType<Border>(Preview(window));
        var text = Assert.Single(preview.GetVisualDescendants().OfType<TextBlock>());
        text.Text = string.Concat(Enumerable.Repeat("A very long synthetic chat title ", 12));
        Settle(window);
        Assert.True(preview.Bounds.Width <= preview.MaxWidth + 0.5, $"{preview.Bounds.Width} > {preview.MaxWidth}");
        Assert.Single(text.TextLayout.TextLines);
        Assert.True(text.TextLayout.TextLines[0].HasCollapsed);
        window.MouseUp(start, MouseButton.Left);
        Settle(window);
        Assert.Null(Preview(window));
        Assert.NotEqual("loose", f.Model.Selected?.Id); // the drag did not open the chat

        // A plain click never shows a preview and still opens the chat.
        Click(window, ChatButton(window, "Loose chat"));
        Assert.Null(Preview(window));
        await WaitAsync(window, () => f.Model.Selected?.Id == "loose");
        Assert.Equal(0, f.Store.Applies);
    }
}

internal static class ProjectDragPreviewTestExtensions
{
    public static ListBox ChatList(this Window window) =>
        window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "ChatList");
}
