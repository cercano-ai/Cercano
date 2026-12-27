using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Xunit;

namespace Cercano.Desktop.Tests;

/// <summary>Task tab lifecycle parity with the terminal
/// (source/clients/cli/internal/ui/task_subscription.go, chat_tabs.go,
/// task_terminal_retire_test.go).</summary>
public sealed class TaskTabLifecycleTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    [Fact]
    public async Task CompletedTaskRetiresItsTab()
    {
        using var feed = new Feed(Snapshot("t", "child", "running"));
        var vm = await OpenAsync(feed);
        Assert.Single(vm.TaskTabs);
        await feed.PublishAsync(Snapshot("t", "child", "completed"));
        Assert.Empty(vm.TaskTabs);
        Assert.True(vm.MainVisible);
        Assert.False(feed.FeedToken.IsCancellationRequested);
        await DisposeAsync(vm);
    }

    [Fact]
    public async Task SelectedCompletedTaskRetiresWithFallbackToPreviousTab()
    {
        using var feed = new Feed(Snapshot("a", "child-a", "running"), Snapshot("b", "child-b", "running"),
            Snapshot("c", "child-c", "running"));
        var vm = await OpenAsync(feed);
        var tabs = vm.TaskTabs;
        Assert.Equal(["a", "b", "c"], tabs.Select(t => t.Id));
        tabs[1].Open();
        await feed.PublishAsync(Snapshot("b", "child-b", "completed"));
        Assert.Equal(["a", "c"], vm.TaskTabs.Select(t => t.Id));
        Assert.Same(tabs[0], vm.ActiveTask); // previous tab in the strip, not main.
        Assert.True(tabs[0].IsActive);
        Assert.False(tabs[1].IsActive);
        tabs[0].Open();
        await feed.PublishAsync(Snapshot("a", "child-a", "completed"));
        Assert.True(vm.MainVisible); // first tab falls back to main.
        Assert.Equal(["child-b", "child-a"], feed.Dismissed); // persisted like an explicit close.
        Assert.False(feed.FeedToken.IsCancellationRequested);
        await DisposeAsync(vm);
    }

    [Fact]
    public async Task RetiredTabKeepsProgressAndMessagesForReopen()
    {
        using var feed = new Feed(Snapshot("t", "child", "running"));
        var vm = await OpenAsync(feed);
        var tab = Assert.Single(vm.TaskTabs);
        await feed.PublishAsync(new() { Progress = new() { TaskId = "t", ChildId = "child", Sequence = 1, Kind = "model_response", PayloadJson = """{"blocks":[{"type":"text","text":"Reading the file."}]}""" } });
        await feed.PublishAsync(Snapshot("t", "child", "completed"));
        Assert.Empty(vm.TaskTabs);
        Assert.True(vm.HasClosedTabs);
        vm.ReopenTabs();
        Assert.Same(tab, Assert.Single(vm.TaskTabs));
        Assert.Equal(2, tab.Rows.Count);
        Assert.Equal(1, tab.Sequence);
        Assert.Equal(["child"], feed.Reopened);
        tab.Open();
        await vm.ShowTaskMessages();
        Assert.Equal(("parent", "t", "child"), Assert.Single(feed.MessageReads));
        Assert.Equal("kept", vm.TaskRows![0].Text);
        // A reopened (restored) tab is never auto-retired again.
        await feed.PublishAsync(Snapshot("t", "child", "completed"));
        Assert.Same(tab, Assert.Single(vm.TaskTabs));
        await DisposeAsync(vm);
    }

    [Fact]
    public async Task OffscreenFailureRetiresButWatchedFailureStaysUntilExplicitClose()
    {
        using var feed = new Feed(Snapshot("a", "child-a", "running"), Snapshot("b", "child-b", "running"));
        var vm = await OpenAsync(feed);
        var watched = vm.TaskTabs[1];
        await feed.PublishAsync(new() { Task = new() { TaskId = "a", ChildId = "child-a", ParentId = "parent", Status = "failed", Error = "boom" } });
        Assert.Same(watched, Assert.Single(vm.TaskTabs));
        Assert.True(vm.MainVisible);

        watched.Open();
        await feed.PublishAsync(new() { Task = new() { TaskId = "b", ChildId = "child-b", ParentId = "parent", Status = "failed", Error = "refused" } });
        Assert.Same(watched, Assert.Single(vm.TaskTabs));
        Assert.Same(watched, vm.ActiveTask);
        Assert.Contains("Task failed: refused", Enumerable.Range(0, watched.Rows.Count).Select(i => watched.Rows[i].Text));
        vm.ShowMain(); // navigation does not close a post-mortem tab...
        Assert.Same(watched, Assert.Single(vm.TaskTabs));
        watched.Close(); // ...only an explicit close does.
        Assert.Empty(vm.TaskTabs);
        Assert.Equal(["child-a", "child-b"], feed.Dismissed);
        await DisposeAsync(vm);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    public async Task BudgetDenialClosesLiveTab(bool denied, bool restored, bool wantClosed)
    {
        using var feed = new Feed(Snapshot("t", "child", "safe_paused"));
        var vm = await OpenAsync(feed);
        var tab = Assert.Single(vm.TaskTabs);
        if (restored)
        {
            tab.Close();
            vm.ReopenTabs();
        }
        tab.Open();
        await feed.PublishAsync(new() { Task = new() { TaskId = "t", ChildId = "child", ParentId = "parent",
            Status = "failed", Error = "budget extension declined; partial work retained", BudgetDenied = denied } });
        if (!wantClosed)
        {
            Assert.Same(tab, Assert.Single(vm.TaskTabs));
            Assert.Same(tab, vm.ActiveTask);
        }
        else
        {
            Assert.Empty(vm.TaskTabs);
            Assert.True(vm.MainVisible);
            await feed.PublishAsync(Snapshot("t", "child", "failed", denied: true));
            Assert.Empty(vm.TaskTabs); // a late snapshot does not resurrect it.
        }
        Assert.False(feed.FeedToken.IsCancellationRequested);
        await DisposeAsync(vm);
    }

    [Fact]
    public async Task TerminalReplayOpensNoNewTabs()
    {
        using var feed = new Feed(Snapshot("done", "c1", "completed"), Snapshot("bad", "c2", "failed"),
            Snapshot("stop", "c3", "stopped"), Snapshot("int", "c4", "interrupted"),
            new() { Progress = new() { TaskId = "bad", ChildId = "c2", Sequence = 1, Kind = "note", PayloadJson = """{"note_kind":"degraded","text":"Result degraded."}""" } },
            Snapshot("live", "c5", "running"));
        var vm = await OpenAsync(feed);
        var live = Assert.Single(vm.TaskTabs);
        Assert.Equal("live", live.Id);
        Assert.Equal(1, live.Number); // no ordinals burned on skipped terminal tasks.
        Assert.False(vm.HasClosedTabs);
        Assert.False(vm.TaskFeedLost);
        Assert.Empty(feed.Dismissed); // history is not dismissed.

        // A reconnect replay with the live task now terminal and a new terminal task.
        feed.Initial = [Snapshot("live", "c5", "completed"), Snapshot("other", "c6", "completed")];
        feed.End();
        await vm.TaskReader.WaitAsync(Timeout);
        Assert.True(vm.TaskFeedLost);
        vm.RetryTasks();
        await feed.PublishAsync(new() { SnapshotComplete = true });
        Assert.Empty(vm.TaskTabs);
        Assert.Equal(["c5"], feed.Dismissed);
        vm.ReopenTabs();
        Assert.Same(live, Assert.Single(vm.TaskTabs));
        await DisposeAsync(vm);
    }

    [Theory]
    [InlineData("stopped")]
    [InlineData("interrupted")]
    public async Task StoppedAndInterruptedWaitForNextTurnSweep(string status)
    {
        using var feed = new Feed(Snapshot("a", "child-a", "running"), Snapshot("b", "child-b", "running"),
            Snapshot("r", "child-r", "running"), Snapshot("p", "child-p", "running"));
        var vm = await OpenAsync(feed);
        var tabs = vm.TaskTabs;
        // Restored and post-mortem tabs are spared by the sweep.
        tabs[2].Close();
        vm.ReopenTabs();
        await feed.PublishAsync(Snapshot("r", "child-r", status));
        tabs[3].Open();
        await feed.PublishAsync(Snapshot("p", "child-p", "failed"));
        tabs[1].Open();
        await feed.PublishAsync(Snapshot("a", "child-a", status));
        await feed.PublishAsync(Snapshot("b", "child-b", status));
        Assert.Equal(4, vm.TaskTabs.Length); // no immediate retirement for stopped/interrupted.
        Assert.Same(tabs[1], vm.ActiveTask);

        vm.ShowMain();
        await SendAsync(vm, feed); // the next turn sweeps finished tabs.
        Assert.Equal(["r", "p"], vm.TaskTabs.Select(t => t.Id));
        Assert.False(feed.FeedToken.IsCancellationRequested);
        await DisposeAsync(vm);
    }

    [Fact]
    public async Task TurnEndSweepSparesTheTabBeingRead()
    {
        using var feed = new Feed(Snapshot("a", "child-a", "running"), Snapshot("b", "child-b", "running"));
        var vm = await OpenAsync(feed);
        var tabs = vm.TaskTabs;
        feed.HoldTurn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var turn = SendAsync(vm, feed);
        await feed.TurnStarted.Task.WaitAsync(Timeout);
        await feed.PublishAsync(Snapshot("a", "child-a", "interrupted"));
        await feed.PublishAsync(Snapshot("b", "child-b", "stopped"));
        tabs[1].Open(); // the user is reading b when the turn ends.
        feed.HoldTurn.SetResult();
        await turn.WaitAsync(Timeout);
        Assert.Same(tabs[1], Assert.Single(vm.TaskTabs));
        vm.ShowMain();
        await SendAsync(vm, feed); // the next turn start sweeps it.
        Assert.Empty(vm.TaskTabs);
        await DisposeAsync(vm);
    }

    [Fact]
    public async Task ExplicitCloseNeverStopsAndStaysClosed()
    {
        using var feed = new Feed(Snapshot("t", "child", "running"));
        var vm = await OpenAsync(feed);
        var tab = Assert.Single(vm.TaskTabs);
        tab.Open();
        tab.Close();
        Assert.True(vm.MainVisible);
        Assert.Empty(vm.TaskTabs);
        Assert.False(feed.FeedToken.IsCancellationRequested);
        await feed.PublishAsync(Snapshot("t", "child", "running"));
        await feed.PublishAsync(Snapshot("t", "child", "failed"));
        Assert.Empty(vm.TaskTabs); // late events do not resurrect it.
        Assert.Contains("failed", tab.Label); // status keeps tracking for reopen.
        Assert.Equal(["child"], feed.Dismissed);
        await DisposeAsync(vm);
    }

    [Fact]
    public async Task ChatsKeepIsolatedTabs()
    {
        using var feed = new Feed(Snapshot("t", "child", "running"));
        feed.ChatsListed.Add("other");
        feed.Pin = null; // unpinned: the feed follows whichever chat is selected.
        var vm = await OpenAsync(feed);
        Assert.Single(vm.TaskTabs);
        feed.Initial = [Snapshot("o", "other-child", "completed", parent: "other")];
        vm.Selected = vm.Chats.First(chat => chat.Id == "other");
        await feed.PublishAsync(new() { SnapshotComplete = true });
        Assert.Empty(vm.TaskTabs); // terminal replay for the other chat opens nothing.
        Assert.False(vm.HasClosedTabs);
        Assert.Empty(feed.Dismissed);
        await DisposeAsync(vm);
    }

    private static async Task<WorkspaceViewModel> OpenAsync(Feed feed)
    {
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(feed, "fake", feed.Lifetime);
        vm.Selected = vm.Chats.First(chat => chat.Id == "parent");
        await vm.HistoryLoaded;
        await feed.PublishAsync(new Agent.TaskSubscriptionEvent { SnapshotComplete = true });
        return vm;
    }

    private static async Task SendAsync(WorkspaceViewModel vm, Feed feed)
    {
        vm.Draft = "next";
        Assert.True(vm.CanSend);
        await vm.Send();
        Assert.False(feed.FeedToken.IsCancellationRequested);
    }

    private static async Task DisposeAsync(WorkspaceViewModel vm)
    {
        vm.Selected = null; // leaving the chat ends observation.
        await vm.TaskReader.WaitAsync(Timeout);
    }

    private static Agent.TaskSubscriptionEvent Snapshot(string task, string child, string status,
        bool denied = false, string parent = "parent") => new()
    {
        Task = new() { TaskId = task, ChildId = child, ParentId = parent, Status = status, Task = "work", BudgetDenied = denied }
    };

    internal sealed class Feed(params Agent.TaskSubscriptionEvent[] initial)
        : IAgentSession, ITaskFeed, ISubagentVisibilitySession, ITaskMessages, ITurnSession
    {
        public string? Pin = "parent";
        public string? PinnedConversation => Pin;
        public TaskCompletionSource? HoldTurn;
        public TaskCompletionSource TurnStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            [EnumeratorCancellation] CancellationToken token)
        {
            TurnStarted.TrySetResult();
            if (HoldTurn is { } hold) await hold.Task.WaitAsync(token);
            yield return new() { FinalResponse = new() { Output = "ok" } };
        }
        private readonly CancellationTokenSource lifetime = new();
        private Channel<(Agent.TaskSubscriptionEvent Event, TaskCompletionSource Seen)> updates =
            Channel.CreateUnbounded<(Agent.TaskSubscriptionEvent, TaskCompletionSource)>();
        public Agent.TaskSubscriptionEvent[] Initial { get; set; } = initial;
        public CancellationToken Lifetime => lifetime.Token;
        public CancellationToken FeedToken { get; private set; }
        public int Follows;
        public List<string> Dismissed { get; } = [];
        public List<string> Reopened { get; } = [];
        public List<(string Parent, string Task, string Child)> MessageReads { get; } = [];
        public List<string> ChatsListed { get; } = ["parent"];

        public async IAsyncEnumerable<Agent.TaskSubscriptionEvent> FollowTasksAsync(string parent,
            IReadOnlyDictionary<string, long> cursors, [EnumeratorCancellation] CancellationToken token)
        {
            FeedToken = token;
            Follows++;
            var reader = updates.Reader;
            foreach (var item in Initial) yield return item;
            await foreach (var (item, seen) in reader.ReadAllAsync(token))
            {
                yield return item;
                seen.SetResult();
            }
        }

        public async Task PublishAsync(Agent.TaskSubscriptionEvent item)
        {
            var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await updates.Writer.WriteAsync((item, seen));
            await seen.Task.WaitAsync(Timeout);
        }

        /// <summary>Ends the current stream; a later follow gets a fresh channel.</summary>
        public void End()
        {
            updates.Writer.TryComplete();
            updates = Channel.CreateUnbounded<(Agent.TaskSubscriptionEvent, TaskCompletionSource)>();
        }

        public Task<IReadOnlyList<Agent.SubAgentConversation>> ListAsync(string parent, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<Agent.SubAgentConversation>>([]);
        public Task<bool> DismissAsync(string conversation, CancellationToken token)
        {
            Dismissed.Add(conversation);
            return Task.FromResult(true);
        }
        public Task<bool> ReopenAsync(string conversation, CancellationToken token)
        {
            Reopened.Add(conversation);
            return Task.FromResult(true);
        }
        public Task<Agent.GetTaskMessagesResponse> ReadTaskMessagesAsync(string parent, string task, string child,
            CancellationToken token)
        {
            MessageReads.Add((parent, task, child));
            return Task.FromResult(new Agent.GetTaskMessagesResponse
            {
                Messages = { new Agent.TaskMessage { Role = "assistant", Text = "kept" } }
            });
        }
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>(ChatsListed.Select(id => new ChatSummary(id, id, "", "")).ToArray());
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) =>
            AsyncEnumerable.Empty<HistoryPage>();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { lifetime.Cancel(); lifetime.Dispose(); }
    }
}
