using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Tab strip polish: Main, then the task tabs contiguous inside the scrolling
// strip with inset dividers; Reopen tabs pinned far right outside the scroller;
// the task close × is a bare transparent glyph that never paints a button box.
public class TaskTabStripWindowTests
{
    [AvaloniaFact]
    public async Task TaskTabsFollowMainAndReopenIsPinnedRightOutsideTheScroller()
    {
        using var feed = new Feed();
        var (vm, window) = await OpenAsync(feed);
        try
        {
            for (var i = 1; i <= 8; i++)
                await feed.PublishAsync(Snapshot($"task{i}", $"Review the layout of panel number {i}"));
            await feed.PublishAsync(new() { SnapshotComplete = true });
            await Until(() => TaskTabButtons(window).Count == 8);

            var main = MainButton(window);
            var tabs = TaskTabButtons(window);
            var scroller = main.FindAncestorOfType<ScrollViewer>();
            Assert.NotNull(scroller);
            Assert.All(tabs, t => Assert.Same(scroller, t.FindAncestorOfType<ScrollViewer>()));

            // Main comes first, and the first task tab follows it with only a divider gap.
            var mainRight = X(main, window) + main.Bounds.Width;
            var firstLeft = X(tabs[0], window);
            Assert.InRange(firstLeft - mainRight, 0, 12);
            foreach (var other in StripButtons(window).Where(b => b != main && !tabs.Contains(b) &&
                                                                  !b.Classes.Contains("tab-close") && b.IsEffectivelyVisible &&
                                                                  b.FindAncestorOfType<Avalonia.Controls.Primitives.ScrollBar>() == null))
                Assert.False(X(other, window) > X(main, window) && X(other, window) < firstLeft,
                    $"'{other.Content}' sits between Main and the task tabs");

            // Inset dividers between Main and each task tab: thin and shorter than the tab.
            var dividers = scroller.GetVisualDescendants().OfType<Border>()
                .Where(b => b.Classes.Contains("tab-divider") && b.IsEffectivelyVisible).ToList();
            Assert.Equal(tabs.Count, dividers.Count);
            Assert.All(dividers, d =>
            {
                Assert.InRange(d.Bounds.Width, 0.5, 1.5);
                Assert.InRange(d.Bounds.Height, 4, main.Bounds.Height - 4);
            });

            // Active tab keeps the orange underline.
            Click(window, tabs[2]);
            Assert.True(vm.TaskTabs[2].IsActive);
            Assert.Contains("active", TaskTabButtons(window)[2].Classes);
            Assert.Equal(new Thickness(0, 0, 0, 2), TaskTabButtons(window)[2].BorderThickness);
            Assert.Equal(Brush(window, "Orange"), Color(TaskTabButtons(window)[2].BorderBrush));

            // Close two tabs through the ×; Reopen tabs appears pinned at the far right.
            Click(window, CloseButtons(window)[0]);
            Click(window, CloseButtons(window)[0]);
            Assert.Equal(6, TaskTabButtons(window).Count);
            Assert.True(vm.HasClosedTabs);
            var reopen = ReopenButton(window);
            Assert.True(reopen.IsEffectivelyVisible);
            Assert.NotSame(scroller, reopen.FindAncestorOfType<ScrollViewer>());
            var strip = scroller.FindAncestorOfType<Border>()!;
            var stripRight = X(strip, window) + strip.Bounds.Width;
            Assert.InRange(stripRight - (X(reopen, window) + reopen.Bounds.Width), 0, strip.Padding.Right + 1);
            Assert.True(X(scroller, window) + scroller.Bounds.Width <= X(reopen, window) + 0.5,
                "the scroller overlaps Reopen tabs");
            Assert.True(scroller.Extent.Width > scroller.Viewport.Width, "fixture must overflow the strip");

            // Scrolling the tabs leaves Reopen in place.
            var before = X(reopen, window);
            scroller.Offset = new Vector(scroller.Extent.Width, 0);
            window.UpdateLayout();
            Assert.Equal(before, X(reopen, window), 1);

            Click(window, reopen);
            Assert.False(vm.HasClosedTabs);
            Assert.False(ReopenButton(window).IsEffectivelyVisible);
            Assert.Equal(8, TaskTabButtons(window).Count);
            Assert.True(vm.TaskTabs.Single(t => t.Id == "task3").IsActive);
            Click(window, main);
            Assert.True(vm.MainVisible);
            Assert.Empty(feed.StopRequests);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task CloseGlyphIsTransparentOnHoverWithFocusAndLabel()
    {
        using var feed = new Feed();
        var (vm, window) = await OpenAsync(feed);
        try
        {
            await feed.PublishAsync(Snapshot("task1", "Review the layout"));
            await feed.PublishAsync(new() { SnapshotComplete = true });
            await Until(() => TaskTabButtons(window).Count == 1);
            var close = Assert.Single(CloseButtons(window));
            Assert.Equal("Close task tab", AutomationProperties.GetName(close));
            Assert.True(close.Bounds.Width >= 20 && close.Bounds.Height >= 24,
                $"hit area {close.Bounds.Width}x{close.Bounds.Height}");
            AssertTransparent(close);
            var resting = Color(close.Foreground);

            var center = close.TranslatePoint(new Point(close.Bounds.Width / 2, close.Bounds.Height / 2), window)!.Value;
            window.MouseMove(center);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.True(close.IsPointerOver);
            AssertTransparent(close);
            Assert.NotEqual(resting, Color(close.Foreground));

            // Edge of the hit area still targets the ×, not the tab label.
            var edge = close.TranslatePoint(new Point(close.Bounds.Width - 2, 2), window)!.Value;
            window.MouseMove(edge);
            Dispatcher.UIThread.RunJobs();
            Assert.True(close.IsPointerOver);

            window.MouseMove(new Point(5, 400));
            Dispatcher.UIThread.RunJobs();
            close.Focus(NavigationMethod.Tab);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.True(close.IsFocused);
            AssertTransparent(close);
            Assert.True(close.GetVisualDescendants().OfType<Border>().Any(b =>
                    b.BorderThickness.Left > 0 && Color(b.BorderBrush) is { A: > 0 }) ||
                Color(close.Foreground) != resting, "keyboard focus is not visible");

            Click(window, close);
            Assert.Empty(TaskTabButtons(window));
            Assert.True(vm.HasClosedTabs);
        }
        finally { window.Close(); }
    }

    private static void AssertTransparent(Button close)
    {
        Assert.Equal(0, Color(close.Background)?.A ?? 0);
        foreach (var visual in close.GetVisualDescendants())
        {
            var fill = visual switch
            {
                Border b => b.Background,
                ContentPresenter p => p.Background,
                Panel p => p.Background,
                _ => null
            };
            Assert.True((Color(fill)?.A ?? 0) == 0, $"{visual.GetType().Name} paints {fill}");
        }
    }

    private static Color? Color(IBrush? brush) => (brush as ISolidColorBrush)?.Color;

    private static Color? Brush(MainWindow window, string key) =>
        window.TryFindResource(key, window.ActualThemeVariant, out var value) ? Color(value as IBrush) : null;

    private static double X(Visual v, MainWindow window) => v.TranslatePoint(new Point(0, 0), window)!.Value.X;

    private static async Task<(WorkspaceViewModel, MainWindow)> OpenAsync(Feed feed)
    {
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(feed, "fixture", feed.Lifetime);
        vm.Selected = Assert.Single(vm.Chats);
        await vm.HistoryLoaded;
        var window = new MainWindow { Width = 1200, Height = 800, DataContext = vm };
        window.Show();
        return (vm, window);
    }

    private static Agent.TaskSubscriptionEvent Snapshot(string id, string task) => new()
    {
        Task = new()
        {
            ParentId = "parent", TaskId = id, ChildId = "child-" + id, Status = "running",
            Task = task, SupportsOwnedStop = true
        }
    };

    private static IEnumerable<Button> StripButtons(MainWindow window) =>
        MainButton(window).FindAncestorOfType<ScrollViewer>()!.FindAncestorOfType<Border>()!
            .GetVisualDescendants().OfType<Button>();

    private static List<Button> TaskItems(MainWindow window, Func<Button, bool> pick)
    {
        window.UpdateLayout();
        return window.GetVisualDescendants().OfType<ItemsControl>()
            .Where(i => ReferenceEquals(i.ItemsSource, (window.DataContext as WorkspaceViewModel)?.TaskTabs) ||
                        i.ItemsSource is TaskTab[])
            .SelectMany(i => i.GetVisualDescendants().OfType<Button>())
            .Where(b => pick(b) && b.IsEffectivelyVisible).ToList();
    }

    private static List<Button> TaskTabButtons(MainWindow window) => TaskItems(window, b => b.Classes.Contains("tab"));

    private static List<Button> CloseButtons(MainWindow window) =>
        TaskItems(window, b => AutomationProperties.GetName(b) == "Close task tab");

    private static Button MainButton(MainWindow window) =>
        window.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Main");

    private static Button ReopenButton(MainWindow window)
    {
        window.UpdateLayout();
        return window.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Reopen tabs");
    }

    private static void Click(MainWindow window, Button button)
    {
        window.UpdateLayout();
        button.BringIntoView();
        window.UpdateLayout();
        var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window);
        Assert.NotNull(point);
        window.MouseMove(point.Value);
        window.MouseDown(point.Value, MouseButton.Left);
        window.MouseUp(point.Value, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 150 && !done(); i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(20);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(done());
    }

    private sealed class Feed : IAgentSession, ITurnSession, ITaskFeed, IOwnedTaskStop
    {
        private readonly CancellationTokenSource lifetime = new();
        private readonly Channel<(Agent.TaskSubscriptionEvent Event, TaskCompletionSource Seen)> updates =
            Channel.CreateUnbounded<(Agent.TaskSubscriptionEvent, TaskCompletionSource)>();
        public CancellationToken Lifetime => lifetime.Token;
        public string? PinnedConversation => "parent";
        public List<Agent.StopOwnedTaskRequest> StopRequests { get; } = [];

        public async IAsyncEnumerable<Agent.TaskSubscriptionEvent> FollowTasksAsync(string parent,
            IReadOnlyDictionary<string, long> cursors, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            await foreach (var (item, seen) in updates.Reader.ReadAllAsync(token))
            {
                yield return item;
                seen.TrySetResult();
            }
        }

        public async Task PublishAsync(Agent.TaskSubscriptionEvent item)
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

        public Task<Agent.StopOwnedTaskResponse> StopOwnedTaskAsync(Agent.StopOwnedTaskRequest request, CancellationToken token)
        {
            StopRequests.Add(request);
            return Task.FromResult(new Agent.StopOwnedTaskResponse { Requested = true });
        }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("parent", "Parent", "", "")]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) =>
            AsyncEnumerable.Empty<HistoryPage>();
        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token) =>
            throw new NotSupportedException();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { lifetime.Cancel(); lifetime.Dispose(); }
    }
}
