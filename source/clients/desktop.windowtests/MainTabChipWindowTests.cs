using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;
using Path = Avalonia.Controls.Shapes.Path;

namespace Cercano.Desktop.WindowTests;

// Main tab carries a chat-model chip immediately after its label: two independent
// click/keyboard targets under one shared orange active underline. The chip keeps
// every CanPickSessionModel guard. Reopen closed task tabs is a vector icon pinned
// far right outside the scroller, visible only when there is something to restore.
public class MainTabChipWindowTests
{
    [AvaloniaFact]
    public async Task ChipFollowsMainLabelUnderOneSharedUnderlineWithIndependentTargets()
    {
        using var feed = new Feed();
        var (vm, window) = await OpenAsync(feed);
        try
        {
            await feed.PublishAsync(Snapshot("task1", "Review the layout"));
            await feed.PublishAsync(new() { SnapshotComplete = true });
            await Until(() => TaskTabs(window).Count == 1);
            Assert.True(vm.CanPickSessionModel);

            var main = MainButton(window);
            var chip = Chip(window);
            Assert.True(chip.IsEffectivelyVisible);
            Assert.DoesNotContain(Buttons(window), b => b.Content as string == "Chat model…");

            // Layout: chip sits immediately right of Main, inside the scroller, before any task tab.
            var scroller = main.FindAncestorOfType<ScrollViewer>()!;
            Assert.Same(scroller, chip.FindAncestorOfType<ScrollViewer>());
            Assert.InRange(X(chip, window) - (X(main, window) + main.Bounds.Width), -0.5, 0.5);
            Assert.True(X(chip, window) + chip.Bounds.Width <= X(TaskTabs(window)[0], window));
            Assert.Equal(Box(window, main).Bottom, Box(window, chip).Bottom, 0.5);
            Assert.Equal(main.Bounds.Height, chip.Bounds.Height, 0.5);
            Assert.True(chip.Bounds.Width >= 20 && chip.Bounds.Height >= 24, $"chip {chip.Bounds.Size}");
            Assert.NotNull(chip.GetVisualDescendants().OfType<Path>().SingleOrDefault());

            // Shared underline spans Main + chip, orange while Main is active, and matches task tabs' 2 DIP.
            var underline = Underline(window);
            Assert.Equal(2, underline.Bounds.Height, 0.01);
            Assert.Equal(X(main, window), X(underline, window), 0.5);
            Assert.Equal(X(chip, window) + chip.Bounds.Width, X(underline, window) + underline.Bounds.Width, 0.5);
            Assert.Equal(Box(window, main).Bottom, Box(window, underline).Bottom, 0.5);
            Assert.Equal(Box(window, TaskTabs(window)[0]).Bottom, Box(window, underline).Bottom, 0.5);
            Assert.Equal(Brush(window, "Orange"), Color(underline.Background));
            Assert.Equal(0, main.BorderThickness.Bottom);
            Assert.Equal(0, chip.BorderThickness.Bottom);

            // Switching to a task tab moves the underline away from Main and hides the chip (guard preserved).
            Click(window, TaskTabs(window)[0]);
            Assert.False(vm.MainVisible);
            Assert.Equal(0, Color(underline.Background)?.A ?? 0);
            Assert.False(vm.CanPickSessionModel);
            Assert.False(chip.IsEffectivelyVisible);
            Assert.Equal(Brush(window, "Orange"), Color(TaskTabs(window)[0].BorderBrush));

            // Clicking Main label shows Main and never opens the model picker.
            Click(window, main);
            Assert.True(vm.MainVisible);
            Assert.Equal(Brush(window, "Orange"), Color(underline.Background));
            Assert.Empty(feed.Reads);
            Assert.True(chip.IsEffectivelyVisible);

            // Clicking the chip opens the picker once and never toggles Main/tab state.
            Click(window, chip);
            await Until(() => feed.Reads.Count == 1);
            await Until(() => ModelPopover(window).IsOpen);
            Assert.True(vm.MainVisible);
            Assert.False(vm.CanPickSessionModel); // in-flight picker guard
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Assert.False(ModelPopover(window).IsOpen);
            await Until(() => vm.CanPickSessionModel);
            Assert.Single(feed.Reads);
            Assert.Equal(0, feed.Writes);
        }
        finally { CloseAll(window); }
    }

    [AvaloniaFact]
    public async Task ChipAndReopenHaveNamesTooltipsKeyboardAndTransparentRest()
    {
        using var feed = new Feed();
        var (vm, window) = await OpenAsync(feed);
        try
        {
            await feed.PublishAsync(Snapshot("task1", "one"));
            await feed.PublishAsync(Snapshot("task2", "two"));
            await feed.PublishAsync(new() { SnapshotComplete = true });
            await Until(() => TaskTabs(window).Count == 2);

            var main = MainButton(window);
            var chip = Chip(window);
            Assert.Equal("Main chat model", AutomationProperties.GetName(chip));
            Assert.Equal("Main chat model", ToolTip.GetTip(chip));
            Assert.True(main.IsTabStop && chip.IsTabStop);
            Assert.NotSame(main, chip);

            // Reopen is absent until a tab is closed.
            Assert.False(Reopen(window).IsEffectivelyVisible);
            Click(window, CloseButtons(window)[0]);
            var reopen = Reopen(window);
            Assert.True(reopen.IsEffectivelyVisible);
            Assert.Equal("Reopen closed task tabs", AutomationProperties.GetName(reopen));
            Assert.Equal("Reopen closed task tabs", ToolTip.GetTip(reopen));
            Assert.Null(reopen.Content as string);
            Assert.NotNull(reopen.GetVisualDescendants().OfType<Path>().SingleOrDefault());
            Assert.True(reopen.Bounds.Width >= 24 && reopen.Bounds.Height >= 24);

            foreach (var button in new[] { chip, reopen })
            {
                window.MouseMove(new Point(5, 790));
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                AssertTransparent(button);
                var rest = Stroke(button);

                window.MouseMove(Center(button, window));
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Assert.True(button.IsPointerOver);
                Assert.NotEqual(rest, Stroke(button));

                window.MouseMove(new Point(5, 790));
                Dispatcher.UIThread.RunJobs();
                button.Focus(NavigationMethod.Tab);
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Assert.True(button.IsFocused);
                Assert.NotEqual(rest, Stroke(button));
                window.Focus();
                Dispatcher.UIThread.RunJobs();
            }

            // Keyboard: Main and chip are separate Tab stops; Enter on each hits only its own action.
            Click(window, TaskTabs(window)[0]);
            Assert.False(vm.MainVisible);
            main.Focus(NavigationMethod.Tab);
            Dispatcher.UIThread.RunJobs();
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.MainVisible);
            Assert.Empty(feed.Reads);

            main.Focus(NavigationMethod.Tab);
            Dispatcher.UIThread.RunJobs();
            window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(chip.IsFocused, $"Tab from Main focused {FocusManager(window)}");
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            await Until(() => feed.Reads.Count == 1 && ModelPopover(window).IsOpen);
            Assert.True(vm.MainVisible);
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Assert.False(ModelPopover(window).IsOpen);
            await Until(() => vm.CanPickSessionModel);

            // Keyboard activation of Reopen restores and hides it again.
            reopen.Focus(NavigationMethod.Tab);
            Dispatcher.UIThread.RunJobs();
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.False(vm.HasClosedTabs);
            Assert.False(Reopen(window).IsEffectivelyVisible);
            Assert.Equal(2, TaskTabs(window).Count);
            Assert.Empty(feed.StopRequests);
        }
        finally { CloseAll(window); }
    }

    [AvaloniaFact]
    public async Task IconStrokesFollowLightAndDarkThemes()
    {
        using var feed = new Feed();
        var (vm, window) = await OpenAsync(feed);
        try
        {
            await feed.PublishAsync(Snapshot("task1", "one"));
            await feed.PublishAsync(new() { SnapshotComplete = true });
            await Until(() => TaskTabs(window).Count == 1);
            Click(window, CloseButtons(window)[0]);
            Click(window, MainButton(window));
            window.MouseMove(new Point(5, 790));
            Dispatcher.UIThread.RunJobs();

            foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            {
                window.RequestedThemeVariant = theme;
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Assert.Equal(Brush(window, "Gold"), Stroke(Chip(window)));    // active Main tint
                Assert.Equal(Brush(window, "Muted"), Stroke(Reopen(window)));
                Assert.Equal(Brush(window, "Orange"), Color(Underline(window).Background));
            }
            Assert.NotEqual(Brush(window, "Muted"), ResourceIn(window, ThemeVariant.Light, "Muted"));
        }
        finally { CloseAll(window); }
    }

    private static Color? ResourceIn(MainWindow window, ThemeVariant theme, string key) =>
        window.TryFindResource(key, theme, out var value) ? Color(value as IBrush) : null;

    private static string FocusManager(MainWindow window) =>
        TopLevel.GetTopLevel(window)?.FocusManager?.GetFocusedElement()?.ToString() ?? "nothing";

    private static void AssertTransparent(Button button)
    {
        Assert.Equal(0, Color(button.Background)?.A ?? 0);
        foreach (var visual in button.GetVisualDescendants())
        {
            var fill = visual switch
            {
                Border b => b.Background,
                Avalonia.Controls.Presenters.ContentPresenter p => p.Background,
                Panel p => p.Background,
                _ => null
            };
            Assert.True((Color(fill)?.A ?? 0) == 0, $"{visual.GetType().Name} paints {fill} at rest");
        }
    }

    private static Color? Stroke(Button b) => Color(b.GetVisualDescendants().OfType<Path>().Single().Stroke);
    private static Color? Color(IBrush? brush) => (brush as ISolidColorBrush)?.Color;
    private static Color? Brush(MainWindow window, string key) =>
        window.TryFindResource(key, window.ActualThemeVariant, out var value) ? Color(value as IBrush) : null;
    private static double X(Visual v, MainWindow window) => v.TranslatePoint(new Point(0, 0), window)!.Value.X;
    private static Rect Box(MainWindow window, Visual v) => new(v.TranslatePoint(new Point(0, 0), window)!.Value, v.Bounds.Size);
    private static Point Center(Button b, MainWindow window) =>
        b.TranslatePoint(new Point(b.Bounds.Width / 2, b.Bounds.Height / 2), window)!.Value;

    private static IEnumerable<Button> Buttons(MainWindow window)
    {
        window.UpdateLayout();
        return window.GetVisualDescendants().OfType<Button>();
    }

    private static Button MainButton(MainWindow window) => Buttons(window).Single(b => b.Content as string == "Main");
    private static Button Chip(MainWindow window) => window.FindControl<Button>("ChatModelButton")!;
    private static Popup ModelPopover(MainWindow window) => window.FindControl<Popup>("ModelPopover")!;
    private static Border Underline(MainWindow window) => window.FindControl<Border>("MainUnderline")!;
    private static Button Reopen(MainWindow window) =>
        Buttons(window).Single(b => AutomationProperties.GetName(b) == "Reopen closed task tabs");

    private static List<Button> TaskItems(MainWindow window, Func<Button, bool> pick) =>
        Buttons(window).Where(b => b.FindAncestorOfType<ItemsControl>() is { } i &&
                                   (ReferenceEquals(i.ItemsSource, (window.DataContext as WorkspaceViewModel)?.TaskTabs) ||
                                    i.ItemsSource is TaskTab[]) &&
                                   pick(b) && b.IsEffectivelyVisible).ToList();

    private static List<Button> TaskTabs(MainWindow window) => TaskItems(window, b => b.Classes.Contains("tab"));
    private static List<Button> CloseButtons(MainWindow window) =>
        TaskItems(window, b => AutomationProperties.GetName(b) == "Close task tab");

    private static void Click(MainWindow window, Button button)
    {
        window.UpdateLayout();
        button.BringIntoView();
        window.UpdateLayout();
        var point = Center(button, window);
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static void CloseAll(MainWindow window)
    {
        foreach (var owned in window.OwnedWindows.ToList()) owned.Close();
        window.Close();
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

    private static async Task<(WorkspaceViewModel, MainWindow)> OpenAsync(Feed feed)
    {
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(feed, "fixture", feed.Lifetime);
        vm.Selected = Assert.Single(vm.Chats);
        await vm.HistoryLoaded;
        var window = new MainWindow { Width = 1200, Height = 800, DataContext = vm };
        window.Show();
        window.MouseMove(new Point(5, 790));
        return (vm, window);
    }

    private static Agent.TaskSubscriptionEvent Snapshot(string id, string task, string status = "running") => new()
    {
        Task = new()
        {
            ParentId = "parent", TaskId = id, ChildId = "child-" + id, Status = status,
            Task = task, SupportsOwnedStop = true
        }
    };

    private sealed class Feed : IAgentSession, ITurnSession, ITaskFeed, IOwnedTaskStop, ISessionModelSession
    {
        private readonly CancellationTokenSource lifetime = new();
        private readonly Channel<(Agent.TaskSubscriptionEvent Event, TaskCompletionSource Seen)> updates =
            Channel.CreateUnbounded<(Agent.TaskSubscriptionEvent, TaskCompletionSource)>();
        public CancellationToken Lifetime => lifetime.Token;
        public string? PinnedConversation => "parent";
        public List<Agent.StopOwnedTaskRequest> StopRequests { get; } = [];
        public List<string> Reads { get; } = [];
        public int Writes { get; private set; }

        public Task<SessionModelOffer> ReadSessionModelAsync(string id, string workDir, CancellationToken token)
        {
            Reads.Add(id);
            return Task.FromResult(new SessionModelOffer(new(new("profile", "model"), null, [new SessionModelTier("economy", "small")]), true,
                (_, _) =>
                {
                    Writes++;
                    return Task.FromResult(new SessionModelStatus(new("profile", "small"), new("profile", "small"), null));
                }));
        }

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
