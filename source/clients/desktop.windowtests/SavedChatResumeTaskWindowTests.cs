using System.Reflection;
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

// Terminal parity (cli/internal/ui/task_subscription.go applyTaskSubscription,
// tab_visibility.go): resuming a saved chat through the window restores the
// visible child task tab, whose saved messages can be read, while Main stays
// selected and terminal children never reopen as tabs.
public class SavedChatResumeTaskWindowTests
{
    [AvaloniaFact]
    public async Task ResumingSavedChatRestoresLiveChildTabWithMessagesKeepsMainAndSkipsTerminalTasks()
    {
        using var app = new CancellationTokenSource();
        using var mine = new Session("mine");
        using var saved = new Session("saved")
        {
            Replay =
            [
                Snapshot("done", "child-done", "completed"),
                Snapshot("bad", "child-bad", "failed"),
                Snapshot("halt", "child-halt", "stopped"),
                Snapshot("cut", "child-cut", "interrupted"),
                // Only saved history can supply the live child. No live snapshot.
                new() { Progress = new() { TaskId = "done", ChildId = "child-done", Sequence = 1, Kind = "note" } },
                new() { SnapshotComplete = true }
            ],
            Children =
            [
                Child("child-done", "done", "completed"), Child("child-bad", "bad", "failed"),
                Child("child-halt", "halt", "stopped"), Child("child-cut", "cut", "interrupted"),
                Child("child-live", "live", "running")
            ]
        };
        IAgentSession current = mine;
        var resumes = new List<string>();
        var vm = new WorkspaceViewModel();
        SetInternal(vm, "AdoptChat", new Action<IAgentSession>(s => current = s));
        SetInternal(vm, "ResumeOwner", new Func<string, CancellationToken, Task<IAgentSession>>((id, _) =>
        {
            resumes.Add(id);
            return Task.FromResult<IAgentSession>(saved);
        }));
        await vm.LoadAsync(mine, "fixture", app.Token);
        await vm.HistoryLoaded;
        var window = new MainWindow { Width = 1200, Height = 800, DataContext = vm };
        window.Show();
        try
        {
            // Browse the saved chat read-only, then resume it from the tab strip.
            vm.Selected = vm.Chats.Single(c => c.Id == "saved");
            await vm.HistoryLoaded;
            await Until(() => vm.CanResumeChat);
            Assert.Empty(TaskTabButtons(window));
            Click(window, ButtonWithText(window, "Resume chat"));
            // Restore (model.go restoreSubAgentTabs): list the persisted children, then
            // hydrate each restorable tab's transcript automatically — no click needed.
            await Until(() => saved.ReplayDelivered && saved.Lists.Count == 1 && saved.MessageReads.Count == 1 &&
                              TaskTabButtons(window).Count == 1 && vm.TaskTabs is [{ Rows.Count: 2 }]);
            await vm.HistoryLoaded;
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(["saved"], resumes);
            Assert.Equal(["saved"], saved.Lists);
            // Only the live child is hydrated; terminal children are never read.
            Assert.Equal(("saved", "live", "child-live"), Assert.Single(saved.MessageReads));
            Assert.Same(saved, current);
            Assert.Equal("saved", vm.Selected?.Id);

            // Only the live child is restored; terminal children stay closed history.
            var tab = Assert.Single(vm.TaskTabs);
            Assert.Equal(("live", "child-live"), (tab.Id, tab.Child));
            Assert.Equal(1, tab.Number); // no ordinals burned on skipped terminal tasks.
            Assert.Contains("running", tab.Label);
            Assert.Equal(tab.Label, Avalonia.Automation.AutomationProperties.GetName(TaskTabButtons(window).Single()));
            Assert.False(vm.HasClosedTabs);
            Assert.False(vm.TaskFeedLost);

            // The restored tab does not steal the main selection.
            Assert.True(vm.MainVisible);
            Assert.Null(vm.ActiveTask);
            Assert.False(tab.IsActive);
            Assert.Contains("active", ButtonWithText(window, "Main").Classes);
            Assert.DoesNotContain("active", TaskTabButtons(window).Single().Classes);
            Assert.True(window.FindControl<Grid>("MainTranscriptPane")!.IsEffectivelyVisible);
            Assert.True(vm.ShowComposer);

            // The restored tab already holds its saved transcript (SetEntriesSlice
            // replaces the placeholder banner).
            Assert.Equal(["Review the layout", "Layout looks good."],
                Enumerable.Range(0, tab.Rows.Count).Select(i => tab.Rows[i].Text));

            // The user opens the restored tab and reads the hydrated messages directly;
            // opening it triggers no further read.
            Click(window, TaskTabButtons(window).Single());
            Assert.False(vm.MainVisible);
            Assert.Same(tab, vm.ActiveTask);
            Assert.Same(tab.Rows, vm.TaskRows);
            Assert.Same(vm.TaskRows, window.FindControl<Control>("TaskHistory")!.DataContext);
            Assert.Single(saved.MessageReads);

            // Back to Main: the tab stays, still unselected.
            Click(window, ButtonWithText(window, "Main"));
            Assert.True(vm.MainVisible);
            Assert.Same(tab, Assert.Single(vm.TaskTabs));
            Assert.False(tab.IsActive);

            // Resume never dismissed or reopened anything, never stopped a task,
            // and the previous session's feed opened nothing.
            Assert.Empty(saved.Dismissed);
            Assert.Empty(saved.Reopened);
            Assert.Empty(mine.Dismissed);
            Assert.False(mine.Disposed); // Switching owners does not close the previous chat.
            Assert.All(mine.Follows, parent => Assert.Equal("mine", parent));
            Assert.Equal(1, saved.Subscriptions);
            Assert.All(saved.Follows, parent => Assert.Equal("saved", parent));
        }
        finally { window.Close(); app.Cancel(); vm.DisposeRetainedSessions(); }
    }

    [AvaloniaFact]
    public async Task AutomaticallyRestoredRunningTabsRetireOnFeedCompletionAndReturnToMainWithoutStop()
    {
        using var app = new CancellationTokenSource();
        using var mine = new Session("mine");
        using var saved = new Session("saved")
        {
            Children = [Child("child-first", "first", "running"), Child("child-second", "second", "running")],
            Replay =
            [
                Snapshot("first", "child-first", "running", supportsOwnedStop: true),
                Snapshot("second", "child-second", "running", supportsOwnedStop: true),
                new() { SnapshotComplete = true }
            ]
        };
        var vm = new WorkspaceViewModel();
        SetInternal(vm, "AdoptChat", new Action<IAgentSession>(_ => { }));
        SetInternal(vm, "ResumeOwner", new Func<string, CancellationToken, Task<IAgentSession>>((id, _) =>
        {
            Assert.Equal("saved", id);
            return Task.FromResult<IAgentSession>(saved);
        }));
        await vm.LoadAsync(mine, "fixture", app.Token);
        await vm.HistoryLoaded;
        var window = new MainWindow { Width = 1200, Height = 800, DataContext = vm };
        window.Show();
        try
        {
            vm.Selected = vm.Chats.Single(c => c.Id == "saved");
            await vm.HistoryLoaded;
            await Until(() => vm.CanResumeChat);
            Assert.Empty(TaskTabButtons(window));
            Click(window, ButtonWithText(window, "Resume chat"));
            await Until(() => saved.ReplayDelivered && TaskTabButtons(window).Count == 2);
            Assert.Equal([("saved", "first", "child-first"), ("saved", "second", "child-second")], saved.MessageReads);
            Assert.True(vm.MainVisible);

            var selected = vm.TaskTabs.Single(t => t.Id == "second");
            var button = TaskTabButtons(window).Single(b => ReferenceEquals(b.DataContext, selected));
            Click(window, button);
            Assert.Same(selected, vm.ActiveTask);
            Assert.Contains("active", button.Classes);
            Assert.True(vm.CanStopTask); // The live feed granted stop; completing must not use it.

            // One inactive and one selected tab finish on the same live subscription.
            await saved.PublishAsync(Snapshot("first", "child-first", "completed"));
            await saved.PublishAsync(Snapshot("second", "child-second", "completed"));
            Dispatcher.UIThread.RunJobs();

            Assert.Empty(saved.StopRequests);
            Assert.False(vm.TaskFeedLost);
            Assert.Empty(TaskTabButtons(window));
            Assert.Null(vm.ActiveTask);
            Assert.Contains("active", ButtonWithText(window, "Main").Classes);
            Assert.True(window.FindControl<Grid>("MainTranscriptPane")!.IsEffectivelyVisible);
            Assert.False(vm.CanStopTask);
        }
        finally { window.Close(); app.Cancel(); }
    }

    private static void SetInternal(WorkspaceViewModel vm, string name, object value) =>
        typeof(WorkspaceViewModel).GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, value);

    private static Agent.TaskSubscriptionEvent Snapshot(string task, string child, string status, bool supportsOwnedStop = false) => new()
    {
        Task = new()
        {
            ParentId = "saved", TaskId = task, ChildId = child, Status = status, Task = "Review the layout",
            SupportsOwnedStop = supportsOwnedStop
        }
    };

    private static Agent.SubAgentConversation Child(string id, string task, string status) => new()
    {
        Id = id, ParentId = "saved", Title = task, TaskId = task, TaskStatus = status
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

    private static Button ButtonWithText(MainWindow window, string text)
    {
        window.UpdateLayout();
        return window.GetVisualDescendants().OfType<Button>()
            .Single(b => b.Content as string == text && b.IsEffectivelyVisible);
    }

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

    private sealed class Session(string pin)
        : IAgentSession, ITurnSession, ITaskFeed, ITaskMessages, ISubagentVisibilitySession, IOwnedTaskStop
    {
        private readonly Channel<(Agent.TaskSubscriptionEvent Event, TaskCompletionSource Seen)> updates =
            Channel.CreateUnbounded<(Agent.TaskSubscriptionEvent, TaskCompletionSource)>();

        public string? PinnedConversation => pin;
        public Agent.TaskSubscriptionEvent[] Replay { get; init; } = [];
        public Agent.SubAgentConversation[] Children { get; init; } = [];
        public bool ReplayDelivered { get; private set; }
        public int Subscriptions => Follows.Count;
        public List<string> Follows { get; } = [];
        public List<string> Dismissed { get; } = [];
        public List<string> Reopened { get; } = [];
        public List<Agent.StopOwnedTaskRequest> StopRequests { get; } = [];
        public List<(string Parent, string Task, string Child)> MessageReads { get; } = [];

        public async IAsyncEnumerable<Agent.TaskSubscriptionEvent> FollowTasksAsync(string parent,
            IReadOnlyDictionary<string, long> cursors, [EnumeratorCancellation] CancellationToken token)
        {
            Follows.Add(parent);
            await Task.Yield();
            foreach (var item in Replay) yield return item;
            ReplayDelivered = true;
            await foreach (var (item, seen) in updates.Reader.ReadAllAsync(token))
            {
                yield return item;
                seen.TrySetResult(); // The workspace has handled the event before asking for the next one.
            }
        }

        public async Task PublishAsync(Agent.TaskSubscriptionEvent item)
        {
            var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await updates.Writer.WriteAsync((item, seen));
            await seen.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }

        public Task<Agent.StopOwnedTaskResponse> StopOwnedTaskAsync(Agent.StopOwnedTaskRequest request, CancellationToken token)
        {
            StopRequests.Add(request);
            return Task.FromResult(new Agent.StopOwnedTaskResponse { Requested = true });
        }

        public Task<Agent.GetTaskMessagesResponse> ReadTaskMessagesAsync(string parent, string task, string child,
            CancellationToken token)
        {
            MessageReads.Add((parent, task, child));
            return Task.FromResult(new Agent.GetTaskMessagesResponse
            {
                Messages =
                {
                    new Agent.TaskMessage { Role = "user", Text = "Review the layout" },
                    new Agent.TaskMessage { Role = "assistant", Text = "Layout looks good." }
                }
            });
        }

        public List<string> Lists { get; } = [];
        public Task<IReadOnlyList<Agent.SubAgentConversation>> ListAsync(string parent, CancellationToken token)
        {
            lock (Lists) Lists.Add(parent);
            return Task.FromResult<IReadOnlyList<Agent.SubAgentConversation>>(parent == pin ? Children : []);
        }
        public Task<bool> DismissAsync(string child, CancellationToken token) { Dismissed.Add(child); return Task.FromResult(true); }
        public Task<bool> ReopenAsync(string child, CancellationToken token) { Reopened.Add(child); return Task.FromResult(true); }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("mine", "Mine", "", ""), new("saved", "Saved chat", "", "")]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) =>
            AsyncEnumerable.Empty<HistoryPage>();
        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token) =>
            throw new NotSupportedException();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }
}
