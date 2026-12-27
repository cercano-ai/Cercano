using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// TUI parity (cli/internal/ui/task_subscription.go, task_terminal_retire_test.go,
// task_orphan_replay_test.go): a live task tab that reaches `completed` retires
// itself even while it is the active tab, focus falls back to Main, nothing
// stops the task, and automatic replay never reopens a terminal task tab.
public class TaskTabRetireWindowTests
{
    [AvaloniaFact]
    public async Task ActiveCompletedTabDisappearsAndMainStaysUsableWithoutStopOrReplayReopen()
    {
        using var feed = new Feed();
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(feed, "fixture", feed.Lifetime);
        vm.Selected = Assert.Single(vm.Chats);
        await vm.HistoryLoaded;
        var window = new MainWindow { Width = 1200, Height = 800, DataContext = vm };
        window.Show();
        try
        {
            await feed.PublishAsync(Snapshot("running"));
            await feed.PublishAsync(new() { SnapshotComplete = true });
            await Until(() => TaskTabButtons(window).Count == 1);

            // The user opens the running task tab through the actual tab strip.
            Click(window, TaskTabButtons(window).Single());
            Assert.False(vm.MainVisible);
            Assert.True(Assert.Single(vm.TaskTabs).IsActive);
            Assert.True(vm.CanStopTask);

            // The task finishes on its own while its tab is on screen.
            await feed.PublishAsync(Snapshot("completed"));
            await Until(() => TaskTabButtons(window).Count == 0);
            Assert.Empty(vm.TaskTabs);
            Assert.Null(vm.ActiveTask);
            Assert.True(vm.MainVisible);
            Assert.True(vm.HasClosedTabs); // Still available for explicit review.
            Assert.Contains("active", MainButton(window).Classes);
            Assert.False(vm.CanStopTask);

            // Main selection works from the strip after the retirement.
            Click(window, MainButton(window));
            Assert.True(vm.MainVisible);
            Assert.Contains("active", MainButton(window).Classes);

            // A repeated terminal snapshot on the same feed does not resurrect it.
            await feed.PublishAsync(Snapshot("completed"));
            await feed.PublishAsync(new() { SnapshotComplete = true });
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(TaskTabButtons(window));

            // Reconnect: the fresh subscription replays the terminal task. No tab reopens.
            feed.Replay = [Snapshot("completed"), new() { SnapshotComplete = true }];
            feed.End();
            await Until(() => vm.TaskFeedLost);
            Click(window, window.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Content as string == "Task status unknown · Retry"));
            await Until(() => feed.Subscriptions == 2 && !vm.TaskFeedLost && feed.ReplayDelivered);
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(vm.TaskTabs);
            Assert.Empty(TaskTabButtons(window));
            Assert.True(vm.MainVisible);

            Assert.Empty(feed.StopRequests); // Completion never issues a task stop.
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task FreshSubscriptionReplayingACompletedTaskOpensNoTab()
    {
        using var feed = new Feed { Replay = [Snapshot("completed"), new() { SnapshotComplete = true }] };
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(feed, "fixture", feed.Lifetime);
        vm.Selected = Assert.Single(vm.Chats);
        await vm.HistoryLoaded;
        var window = new MainWindow { Width = 1200, Height = 800, DataContext = vm };
        window.Show();
        try
        {
            await Until(() => feed.ReplayDelivered);
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(vm.TaskTabs);
            Assert.Empty(TaskTabButtons(window));
            Assert.True(vm.MainVisible);
            Assert.Empty(feed.StopRequests);
        }
        finally { window.Close(); }
    }

    private static Agent.TaskSubscriptionEvent Snapshot(string status) => new()
    {
        Task = new()
        {
            ParentId = "parent", TaskId = "task", ChildId = "child", Status = status,
            Task = "Review the layout", SupportsOwnedStop = true
        }
    };

    private static List<Button> TaskTabButtons(MainWindow window)
    {
        window.UpdateLayout();
        return window.GetVisualDescendants().OfType<ItemsControl>()
            .Where(i => ReferenceEquals(i.ItemsSource, (window.DataContext as WorkspaceViewModel)?.TaskTabs) ||
                        i.ItemsSource is TaskTab[])
            .SelectMany(i => i.GetVisualDescendants().OfType<Button>())
            .Where(b => b.Classes.Contains("tab") && b.IsEffectivelyVisible).ToList();
    }

    private static Button MainButton(MainWindow window) =>
        window.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Main");

    private static void Click(MainWindow window, Button button)
    {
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

    private sealed class Feed : IAgentSession, ITurnSession, ITaskFeed, IOwnedTaskStop, ISubagentVisibilitySession
    {
        private readonly CancellationTokenSource lifetime = new();
        private Channel<(Agent.TaskSubscriptionEvent Event, TaskCompletionSource Seen)> updates = NewChannel();
        public CancellationToken Lifetime => lifetime.Token;
        public string? PinnedConversation => "parent";
        public Agent.TaskSubscriptionEvent[] Replay { get; set; } = [];
        public bool ReplayDelivered { get; private set; }
        public int Subscriptions { get; private set; }
        public int Dismissals { get; private set; }
        public List<Agent.StopOwnedTaskRequest> StopRequests { get; } = [];

        private static Channel<(Agent.TaskSubscriptionEvent, TaskCompletionSource)> NewChannel() =>
            Channel.CreateUnbounded<(Agent.TaskSubscriptionEvent, TaskCompletionSource)>();

        public async IAsyncEnumerable<Agent.TaskSubscriptionEvent> FollowTasksAsync(string parent,
            IReadOnlyDictionary<string, long> cursors, [EnumeratorCancellation] CancellationToken token)
        {
            Subscriptions++;
            var channel = updates;
            var replay = Replay;
            ReplayDelivered = false;
            await Task.Yield();
            foreach (var item in replay) yield return item;
            ReplayDelivered = true;
            await foreach (var (item, seen) in channel.Reader.ReadAllAsync(token))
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

        public void End()
        {
            updates.Writer.TryComplete();
            updates = NewChannel();
        }

        public Task<Agent.StopOwnedTaskResponse> StopOwnedTaskAsync(Agent.StopOwnedTaskRequest request, CancellationToken token)
        {
            StopRequests.Add(request);
            return Task.FromResult(new Agent.StopOwnedTaskResponse { Requested = true });
        }

        public Task<bool> DismissAsync(string child, CancellationToken token) { Dismissals++; return Task.FromResult(true); }
        public Task<bool> ReopenAsync(string child, CancellationToken token) => Task.FromResult(true);
        public Task<IReadOnlyList<Agent.SubAgentConversation>> ListAsync(string parent, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<Agent.SubAgentConversation>>([]);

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
