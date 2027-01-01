using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SkiaSharp;
using Wire = global::Agent;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Preview pane tabs share the main chat tab strip's one style set: the label is a
// Button.tab (typography, colors, spacing, 2 DIP underline, hover), the close is
// the bare Button.tab-close glyph and the divider is Border.tab-divider, drawn
// only between adjacent tabs.
public sealed class PreviewTabParityWindowTests
{
    [AvaloniaFact]
    public async Task SinglePreviewTabUsesTheMainCloseGlyphAndHasNoDivider()
    {
        using var session = new Session(images: 1);
        var (model, window) = await OpenAsync(session);
        try
        {
            model.Transcript[0].OpenImage(1);
            window.UpdateLayout();
            var tab = Assert.Single(PreviewTabBorders(window));
            Assert.Empty(PreviewDividers(window));

            var close = Assert.Single(PreviewCloses(window));
            AssertMatchesMainClose(window, close);
            Assert.Equal("Close image tab", AutomationProperties.GetName(close));
            Assert.Equal("Close image tab", ToolTip.GetTip(close));

            // Active label: the main strip's own tab classes, Gold text over a 2 DIP Orange underline.
            AssertSharesMainTabStyle(window, TabName(tab), active: true);
            AssertHoverMatchesMainTab(window, TabName(tab));

            Click(window, close);
            Assert.Empty(model.PreviewTabs);
            Assert.Empty(PreviewTabBorders(window));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task DividersSitOnlyBetweenAdjacentTabsAndMatchTheMainDivider()
    {
        using var session = new Session(images: 3);
        var (model, window) = await OpenAsync(session);
        try
        {
            for (var i = 1; i <= 3; i++) model.Transcript[0].OpenImage(i);
            window.UpdateLayout();
            var tabs = PreviewTabBorders(window);
            Assert.Equal(3, tabs.Count);
            AssertDividersBetween(window, tabs);

            // Selection: clicking a tab name activates it; only the active image tab shows its close ×.
            Click(window, TabName(tabs[0]));
            Assert.True(model.PreviewTabs[0].Active);
            AssertSharesMainTabStyle(window, TabName(PreviewTabBorders(window)[0]), active: true);
            AssertSharesMainTabStyle(window, TabName(PreviewTabBorders(window)[1]), active: false);
            var close = Assert.Single(PreviewCloses(window));
            AssertMatchesMainClose(window, close);

            // Closing the first tab hands focus to the (new) first tab and leaves no leading divider.
            Click(window, close);
            Assert.Equal(2, model.PreviewTabs.Count);
            Assert.True(model.PreviewTabs[0].Active);
            AssertDividersBetween(window, PreviewTabBorders(window));

            // Closing down to one tab removes every divider.
            Click(window, Assert.Single(PreviewCloses(window)));
            Assert.Single(model.PreviewTabs);
            Assert.Empty(PreviewDividers(window));
            AssertMatchesMainClose(window, Assert.Single(PreviewCloses(window)));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task ManyPreviewTabsOverflowIntoTheStripScroller()
    {
        using var session = new Session(images: 12);
        var (model, window) = await OpenAsync(session);
        try
        {
            for (var i = 1; i <= 12; i++) model.Transcript[0].OpenImage(i);
            window.UpdateLayout();
            var tabs = PreviewTabBorders(window);
            Assert.Equal(12, tabs.Count);
            var scroller = tabs[0].FindAncestorOfType<ScrollViewer>()!;
            Assert.True(scroller.Extent.Width > scroller.Viewport.Width, "fixture must overflow the preview strip");
            Assert.All(tabs, t => Assert.Same(scroller, t.FindAncestorOfType<ScrollViewer>()));
            AssertDividersBetween(window, tabs);
            Assert.True(model.PreviewTabs[11].Active);
        }
        finally { window.Close(); }
    }

    private static void AssertDividersBetween(MainWindow window, List<Control> tabs)
    {
        var dividers = PreviewDividers(window);
        Assert.Equal(tabs.Count - 1, dividers.Count);
        var main = MainDivider(window);
        for (var i = 0; i < dividers.Count; i++)
        {
            var d = dividers[i];
            Assert.Equal(main.Bounds.Size, d.Bounds.Size);
            Assert.Equal(main.Margin, d.Margin);
            Assert.Equal(Color(main.Background), Color(d.Background));
            Assert.Equal(Named(window, "Line"), Color(d.Background));
            // Each divider sits after tab i and before tab i + 1.
            var left = X(d, window);
            Assert.True(left >= X(tabs[i], window) + tabs[i].Bounds.Width - 0.5, $"divider {i} overlaps tab {i}");
            Assert.True(left + d.Bounds.Width <= X(tabs[i + 1], window) + 0.5, $"divider {i} overlaps tab {i + 1}");
        }
        Assert.True(X(tabs[0], window) <= X(dividers.FirstOrDefault() ?? tabs[0], window), "a divider leads the first tab");
    }

    // The preview label resolves every tab visual from the main strip's Button.tab set.
    private static void AssertSharesMainTabStyle(MainWindow window, Button label, bool active)
    {
        var task = MainTaskTab(window);
        var main = window.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("main"));
        Assert.Contains("tab", label.Classes);
        Assert.DoesNotContain("quiet", label.Classes);
        Assert.Equal(active, label.Classes.Contains("active"));
        Assert.Equal(task.FontFamily, label.FontFamily);
        Assert.Equal(task.FontSize, label.FontSize);
        Assert.Equal(task.FontWeight, label.FontWeight);
        Assert.Equal(task.Padding, label.Padding);
        Assert.Equal(task.CornerRadius, label.CornerRadius);
        Assert.Equal(task.BorderThickness, label.BorderThickness);
        Assert.Equal(new Thickness(0, 0, 0, 2), label.BorderThickness);
        Assert.Equal(task.Bounds.Height, label.Bounds.Height, 0.5);
        Assert.Equal(0, Color(label.Background)?.A ?? 0);
        if (active)
        {
            Assert.True(main.Classes.Contains("active"), "Main is the active-state reference");
            Assert.Equal(Color(main.Foreground), Color(label.Foreground));
            Assert.Equal(Named(window, "Gold"), Color(label.Foreground));
            Assert.Equal(Color((window.FindControl<Border>("MainUnderline")!).Background), Color(label.BorderBrush));
            Assert.Equal(Named(window, "Orange"), Color(label.BorderBrush));
        }
        else
        {
            Assert.False(task.Classes.Contains("active"), "the task tab is the resting-state reference");
            Assert.Equal(Color(task.Foreground), Color(label.Foreground));
            Assert.Equal(Color(task.BorderBrush), Color(label.BorderBrush));
            Assert.Equal(0, Color(label.BorderBrush)?.A ?? 0);
        }
    }

    // Hover paints the same template state on a preview label as on a main-strip task tab.
    private static void AssertHoverMatchesMainTab(MainWindow window, Button label)
    {
        var task = MainTaskTab(window);
        Color? Hovered(Button b)
        {
            window.MouseMove(b.TranslatePoint(new Point(b.Bounds.Width / 2, b.Bounds.Height / 2), window)!.Value);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.True(b.IsPointerOver);
            var presenter = b.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>()
                .First(p => p.Name == "PART_ContentPresenter");
            return Color(presenter.Background);
        }
        Assert.Equal(Hovered(task), Hovered(label));
        window.MouseMove(new Point(5, 700));
        Dispatcher.UIThread.RunJobs();
    }

    private static Button MainTaskTab(MainWindow window)
    {
        window.UpdateLayout();
        return window.GetVisualDescendants().OfType<Button>()
            .Single(b => b.Classes.Contains("tab") && !b.Classes.Contains("main") && b.IsEffectivelyVisible &&
                         !PreviewPane(window).IsVisualAncestorOf(b));
    }

    private static void AssertMatchesMainClose(MainWindow window, Button close)
    {
        var main = MainClose(window);
        Assert.Contains("tab-close", close.Classes);
        Assert.Equal(main.Content, close.Content);
        Assert.Equal("×", close.Content);
        Assert.Equal(main.FontSize, close.FontSize);
        Assert.Equal(main.MinWidth, close.MinWidth);
        Assert.Equal(main.Padding, close.Padding);
        Assert.Equal(main.Bounds.Width, close.Bounds.Width, 0.5);
        Assert.Empty(close.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>());

        // Resting: pointer parked away (a closed tab can leave the next × under the cursor).
        window.MouseMove(new Point(5, 700));
        Dispatcher.UIThread.RunJobs();
        Assert.False(close.IsPointerOver);
        Assert.Equal(Color(main.Foreground), Color(close.Foreground));
        Assert.Equal(Named(window, "Muted"), Color(close.Foreground));
        Assert.Equal(0, Color(close.Background)?.A ?? 0);

        // Hover brightens to the named Strong brush and never paints a box, like the main ×.
        window.MouseMove(close.TranslatePoint(new Point(close.Bounds.Width / 2, close.Bounds.Height / 2), window)!.Value);
        Dispatcher.UIThread.RunJobs();
        Assert.True(close.IsPointerOver);
        Assert.Equal(Named(window, "Strong"), Color(close.Foreground));
        Assert.All(close.GetVisualDescendants().OfType<Border>(), b => Assert.Equal(0, Color(b.Background)?.A ?? 0));
        window.MouseMove(new Point(5, 700));
        Dispatcher.UIThread.RunJobs();
    }

    private static Grid PreviewPane(MainWindow window) => window.FindControl<Grid>("PreviewPane")!;

    private static List<Control> PreviewTabBorders(MainWindow window)
    {
        window.UpdateLayout();
        return PreviewPane(window).GetVisualDescendants().OfType<Control>()
            .Where(b => b.Classes.Contains("preview-tab") && b.IsEffectivelyVisible)
            .OrderBy(b => X(b, window)).ToList();
    }

    private static List<Border> PreviewDividers(MainWindow window)
    {
        window.UpdateLayout();
        return PreviewPane(window).GetVisualDescendants().OfType<Border>()
            .Where(b => b.Classes.Contains("tab-divider") && b.IsEffectivelyVisible)
            .OrderBy(b => X(b, window)).ToList();
    }

    private static List<Button> PreviewCloses(MainWindow window)
    {
        window.UpdateLayout();
        return PreviewPane(window).GetVisualDescendants().OfType<Button>()
            .Where(b => AutomationProperties.GetName(b)?.StartsWith("Close ") == true &&
                        AutomationProperties.GetName(b)!.EndsWith(" tab") && b.IsEffectivelyVisible &&
                        b.GetVisualParent() is Control owner &&
                        owner.GetSelfAndVisualAncestors().OfType<Control>().Any(x => x.Classes.Contains("preview-tab")))
            .ToList();
    }

    private static Button TabName(Control tab) =>
        tab.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("tab-name"));

    private static Button MainClose(MainWindow window)
    {
        window.UpdateLayout();
        return window.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Close task tab" && b.IsEffectivelyVisible);
    }

    private static Border MainDivider(MainWindow window) =>
        window.GetVisualDescendants().OfType<Border>()
            .First(b => b.Classes.Contains("tab-divider") && b.IsEffectivelyVisible && !PreviewPane(window).IsVisualAncestorOf(b));

    private static Color? Color(IBrush? brush) => (brush as ISolidColorBrush)?.Color;

    private static Color? Named(MainWindow window, string key) =>
        window.TryFindResource(key, window.ActualThemeVariant, out var value) ? Color(value as IBrush) : null;

    private static double X(Visual v, MainWindow window) => v.TranslatePoint(new Point(0, 0), window)!.Value.X;

    private static async Task<(WorkspaceViewModel, MainWindow)> OpenAsync(Session session)
    {
        var model = new WorkspaceViewModel();
        await model.LoadAsync(session, "fixture", session.Lifetime);
        model.Selected = Assert.Single(model.Chats);
        await model.HistoryLoaded;
        var window = new MainWindow { Width = 1400, Height = 800, DataContext = model };
        window.Show();
        await session.PublishAsync(new() { Task = new() {
            ParentId = "parent", TaskId = "task1", ChildId = "child-task1", Status = "safe_paused",
            Task = "Review the layout", SupportsOwnedStop = true } });
        await session.PublishAsync(new() { SnapshotComplete = true });
        for (var i = 0; i < 150 && model.TaskTabs.Length == 0; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(20);
        }
        Assert.Single(model.TaskTabs);
        window.UpdateLayout();
        Assert.True(PreviewPane(window).IsVisible, "preview pane must be shown");
        return (model, window);
    }

    private static void Click(MainWindow window, Control control)
    {
        window.UpdateLayout();
        control.BringIntoView();
        window.UpdateLayout();
        Assert.True(control.Bounds.Width > 0 && control.Bounds.Height > 0, $"{control} must be arranged.");
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private sealed class Session(int images) : IAgentSession, ITurnSession, ITaskFeed
    {
        private readonly CancellationTokenSource lifetime = new();
        private readonly Channel<(Wire.TaskSubscriptionEvent Event, TaskCompletionSource Seen)> updates =
            Channel.CreateUnbounded<(Wire.TaskSubscriptionEvent, TaskCompletionSource)>();
        public CancellationToken Lifetime => lifetime.Token;
        public string? PinnedConversation => "parent";

        public async IAsyncEnumerable<Wire.TaskSubscriptionEvent> FollowTasksAsync(string parent,
            IReadOnlyDictionary<string, long> cursors, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            await foreach (var (item, seen) in updates.Reader.ReadAllAsync(token))
            {
                yield return item;
                seen.TrySetResult();
            }
        }

        public async Task PublishAsync(Wire.TaskSubscriptionEvent item)
        {
            var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await updates.Writer.WriteAsync((item, seen));
            for (var i = 0; i < 150 && !seen.Task.IsCompleted; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(20);
            }
            Assert.True(seen.Task.IsCompleted);
        }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("parent", "Parent", "", "")]);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield return new(false, [new() { Id = "ask", Role = "user", ContentJson = ImageContent(images) }]);
        }

        private static string ImageContent(int count)
        {
            using var bitmap = new SKBitmap(8, 6);
            bitmap.Erase(SKColors.Red);
            using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            var data = Convert.ToBase64String(png.ToArray());
            var blocks = new List<object> { new { type = "text", text = "Look" } };
            for (var i = 0; i < count; i++) blocks.Add(new { type = "image", media_type = "image/png", image_data = data });
            return JsonSerializer.Serialize(blocks);
        }

        public IAsyncEnumerable<Wire.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token) =>
            throw new NotSupportedException();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { lifetime.Cancel(); lifetime.Dispose(); }
    }
}
