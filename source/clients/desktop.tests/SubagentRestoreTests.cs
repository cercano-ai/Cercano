using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Grpc.Core;
using Xunit;

namespace Cercano.Desktop.Tests;

/// <summary>Saved child/task tab restore on chat resume and persisted
/// close/reopen outcomes — terminal parity (cli/internal/ui/model.go
/// restoreSubAgentTabs, chat_tabs.go, tab_visibility.go).</summary>
public sealed class SubagentRestoreTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    private static async Task Until(Func<bool> done)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!done() && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.True(done());
    }

    private static Agent.TaskSubscriptionEvent Snap(string task, string child, string status) => new()
    {
        Task = new() { TaskId = task, ChildId = child, ParentId = "parent", Status = status, Task = "work" }
    };

    private static Agent.TaskSubscriptionEvent Done => new() { SnapshotComplete = true };

    internal static Agent.SubAgentConversation Child(string id, string task = "", string status = "") =>
        new() { Id = id, ParentId = "parent", Title = id, TaskId = task, TaskStatus = status };

    private static async Task<WorkspaceViewModel> Load(Session session)
    {
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        Assert.Equal("parent", vm.Selected?.Id);
        await Until(() => session.Follows == 1);
        return vm;
    }

    [Fact]
    public async Task ResumeRestoresOnlyLiveTaskChildrenAndKeepsMainSelected()
    {
        using var session = new Session(Snap("live", "child-live", "running"), Snap("done", "child-done", "completed"),
            Snap("suite_x", "child-suite", "failed"), Done)
        {
            Children =
            [
                Child("child-done", "done", "completed"), Child("child-halt", "halt", "stopped"),
                Child("child-suite", "suite_x", "failed"), Child("child-live", "live", "running")
            ]
        };
        var vm = await Load(session);
        await Until(() => session.Delivered);

        var tab = Assert.Single(vm.TaskTabs);
        Assert.Equal(("live", "child-live", 1), (tab.Id, tab.Child, tab.Number)); // no ordinals burned.
        Assert.Equal("Task 1 · running", tab.Label);
        Assert.Equal(["task"], Enumerable.Range(0, tab.Rows.Count).Select(i => tab.Rows[i].Id)); // one kickoff card.
        Assert.True(vm.MainVisible); // parent selection untouched.
        Assert.Null(vm.ActiveTask);
        Assert.Equal("parent", vm.Selected?.Id);
        Assert.False(vm.HasClosedTabs);
        Assert.Equal(["parent"], session.Listed);
        Assert.Empty(session.Dismissed); // skipping terminal children never dismisses them.
        Assert.Empty(session.Reopened);
        Assert.Empty(session.TurnReads); // task children hydrate via the feed and saved messages.
        Assert.Equal(["child-live"], session.MessageReads); // only the live child's saved messages, once.
    }

    [Fact]
    public async Task RestoredTaskTabLoadsSavedMessagesOnceAndSurvivesAbsentSnapshotWithoutStop()
    {
        var live = Snap("t", "child", "running");
        live.Task.SupportsOwnedStop = true;
        using var session = new Session(live,
            new() { Progress = new() { TaskId = "t", ChildId = "child", Sequence = 1, Kind = "note", PayloadJson = """{"note_kind":"degraded","text":"Result degraded."}""" } }, Done)
        {
            Children = [Child("child", "t", "running")],
            Messages = [new() { Role = "user", Text = "Do it" }, new() { Role = "assistant", Text = "Done so far." }]
        };
        var vm = await Load(session);
        await Until(() => session.Delivered);
        var tab = Assert.Single(vm.TaskTabs);
        // Saved messages first, then live progress; the kickoff card is not duplicated.
        Assert.Equal(["Do it", "Done so far."], Enumerable.Range(0, 2).Select(i => tab.Rows[i].Text));
        Assert.Equal(3, tab.Rows.Count);
        Assert.Equal(["child"], session.MessageReads);
        Assert.Equal("parent", tab.StopParent); // the live snapshot granted stop.

        // Opening the tab reads nothing further; it already shows the saved transcript.
        tab.Open();
        Assert.Same(tab.Rows, vm.TaskRows);
        Assert.Single(session.MessageReads);
        vm.ShowMain();
        await session.PublishAsync(Snap("t", "child", "running"));
        Assert.Single(session.MessageReads); // live updates never re-read saved messages.
    }

    [Fact]
    public async Task RestoredTaskTabAbsentFromSnapshotStaysWithoutStop()
    {
        using var session = new Session(Done)
        {
            Children = [Child("child", "t", "running")],
            Messages = [new() { Role = "assistant", Text = "Saved answer" }]
        };
        var vm = await Load(session);
        await Until(() => session.Delivered);
        var tab = Assert.Single(vm.TaskTabs); // the snapshot did not remove it.
        Assert.Equal("Saved answer", tab.Rows[0].Text);
        Assert.Null(tab.StopParent);

        // Any stale stop grant is revoked when a snapshot omits the task again.
        tab.StopParent = "parent";
        await session.PublishAsync(Done);
        Assert.Same(tab, Assert.Single(vm.TaskTabs));
        Assert.Null(tab.StopParent);
        tab.Open();
        Assert.False(vm.CanStopTask);
        Assert.Same(tab.Rows, vm.TaskRows);
        Assert.Equal(["child"], session.MessageReads);
    }

    [Fact]
    public async Task RestoredTaskTabMessageReadFailureStillRestoresTheTab()
    {
        using var session = new Session(Done)
        {
            Children = [Child("child", "t", "running")],
            MessagesError = new RpcException(new(StatusCode.Unavailable, "secret"))
        };
        var vm = await Load(session);
        await Until(() => session.Delivered);
        var tab = Assert.Single(vm.TaskTabs); // kept though absent from the snapshot.
        Assert.Equal(("t", "child"), (tab.Id, tab.Child));
        Assert.Equal(0, tab.Rows.Count);
        Assert.False(vm.TaskFeedLost);
        Assert.DoesNotContain("secret", vm.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutomaticallyRestoredTasksRetireOnCompletion(bool completedInFirstSnapshot)
    {
        // A fresh workspace resumes two children whose saved list still says running.
        using var session = new Session
        {
            Children = [Child("child-a", "a", "running"), Child("child-b", "b", "running")],
            Messages = [new() { Role = "assistant", Text = "Saved work" }]
        };
        var vm = await Load(session);
        var reader = vm.TaskReader;
        var tabs = vm.TaskTabs;
        Assert.Equal(["a", "b"], tabs.Select(tab => tab.Id));
        var a = tabs[0];
        var b = tabs[1];
        Assert.True(vm.MainVisible);
        Assert.All(tabs, tab =>
        {
            Assert.True(tab.Saved);
            Assert.False(tab.Restored);
            Assert.False(tab.Live);
            Assert.Null(tab.StopParent);
        });
        b.Open();
        Assert.Same(b, vm.ActiveTask);

        var running = Snap("a", "child-a", "running");
        running.Task.SupportsOwnedStop = true;
        await session.PublishAsync(running);
        Assert.Equal("parent", a.StopParent);
        if (!completedInFirstSnapshot)
        {
            running = Snap("b", "child-b", "running");
            running.Task.SupportsOwnedStop = true;
            await session.PublishAsync(running);
            Assert.Equal("parent", b.StopParent);
            await session.PublishAsync(Done);
        }
        await session.PublishAsync(Snap("b", "child-b", "completed"));
        var afterFirst = vm.TaskTabs;
        var firstFallback = vm.ActiveTask;
        if (completedInFirstSnapshot) await session.PublishAsync(Done);
        await session.PublishAsync(Snap("a", "child-a", "completed"));
        await session.PublishAsync(Snap("b", "child-b", "completed")); // replay must not reopen it.

        Assert.True(vm.TaskTabs.Length == 0,
            $"Visible={vm.TaskTabs.Length}; closed={vm.HasClosedTabs}; active={vm.ActiveTask?.Id}; " +
            string.Join("; ", tabs.Select(t => $"{t.Id}: status={t.Status}, saved={t.Saved}, restored={t.Restored}, " +
                $"live={t.Live}, done={t.Done}, postMortem={t.PostMortem}, stop={t.StopParent ?? "none"}")));
        Assert.Same(a, Assert.Single(afterFirst));
        Assert.Same(a, firstFallback);
        Assert.True(vm.MainVisible);
        Assert.False(b.IsActive);
        Assert.True(vm.HasClosedTabs);
        Assert.Equal(["child-b", "child-a"], session.Dismissed);
        Assert.False(reader.IsCompleted); // closing never cancels observation.
        Assert.False(vm.TaskFeedLost);
        Assert.Equal(["child-a", "child-b"], session.MessageReads);
        Assert.All(tabs, tab =>
        {
            Assert.True(tab.Done);
            Assert.Null(tab.StopParent);
            Assert.Equal(1, tab.Rows.Count);
            Assert.Equal("Saved work", tab.Rows[0].Text);
        });
    }

    [Fact]
    public async Task ExplicitlyReopenedRestoredTaskMergesLiveFeedAndSurvivesCompletion()
    {
        using var session = new Session(Snap("t", "child", "running"),
            new() { Progress = new() { TaskId = "t", ChildId = "child", Sequence = 1, Kind = "note", PayloadJson = """{"note_kind":"degraded","text":"Result degraded."}""" } }, Done)
        {
            Children = [Child("child", "t", "running")]
        };
        var vm = await Load(session);
        await Until(() => session.Delivered);
        var tab = Assert.Single(vm.TaskTabs);
        Assert.Equal(1, tab.Sequence);
        var rows = tab.Rows.Count;

        // A stale (already applied) progress record never appends again.
        await session.PublishAsync(new() { Progress = new() { TaskId = "t", ChildId = "child", Sequence = 1, Kind = "note", PayloadJson = """{"note_kind":"degraded","text":"Result degraded."}""" } });
        Assert.Equal(rows, tab.Rows.Count);

        tab.Close();
        vm.ReopenTabs();
        tab.Open();
        Assert.True(tab.Restored);
        Assert.Equal(["child"], session.Reopened);

        await session.PublishAsync(Snap("t", "child", "completed"));
        await session.PublishAsync(Snap("t", "child", "completed"));
        Assert.Same(tab, Assert.Single(vm.TaskTabs));
        Assert.Same(tab, vm.ActiveTask);
        Assert.Equal("Task 1 · completed", tab.Label);
        Assert.Equal(["child"], session.Dismissed); // only the explicit close.
        Assert.Equal(["child"], session.MessageReads);
        Assert.Equal(rows, tab.Rows.Count);
    }

    [Theory]
    [InlineData("failed", false)]
    [InlineData("failed", true)]
    [InlineData("stopped", false)]
    [InlineData("interrupted", false)]
    public async Task AutomaticallyRestoredTaskKeepsExistingNonCompletionBehavior(string status, bool budgetDenied)
    {
        // The authoritative snapshot beats the older list, without dismissing saved history.
        var snapshot = Snap("t", "child", status);
        snapshot.Task.BudgetDenied = budgetDenied;
        using var session = new Session(snapshot, Done) { Children = [Child("child", "t", "running")] };
        var vm = await Load(session);
        await Until(() => session.Delivered);
        var tab = Assert.Single(vm.TaskTabs);
        Assert.Equal($"Task 1 · {status}", tab.Label);
        Assert.True(tab.Done);
        Assert.False(tab.PostMortem);
        Assert.Null(tab.StopParent);
        Assert.Empty(session.Dismissed);
    }

    [Fact]
    public async Task NonTaskChildrenRestoreOnlyWithSubstantiveTranscript()
    {
        using var session = new Session(Done)
        {
            Children = [Child("legacy"), Child("empty"), Child("prompt-only")],
            Turns =
            {
                ["legacy"] = [Turn("user", "text", "Look"), Turn("assistant", "tool_use", "", tool: "read_file"),
                              Turn("assistant", "text", "Found it.")],
                ["empty"] = [],
                ["prompt-only"] = [Turn("user", "text", "Only the prompt")]
            }
        };
        var vm = await Load(session);
        await Until(() => session.Delivered);

        var tab = Assert.Single(vm.TaskTabs);
        Assert.Equal(("legacy", "legacy"), (tab.Id, tab.Child));
        Assert.Equal(["Look", "read_file", "Found it."], Enumerable.Range(0, tab.Rows.Count).Select(i => tab.Rows[i].Text));
        Assert.Equal("Sub-agent 1 · done", tab.Label);
        Assert.Equal(["legacy", "empty", "prompt-only"], session.TurnReads.Select(r => r.Child));
        Assert.All(session.TurnReads, r => Assert.Equal("parent", r.Parent));
        Assert.Empty(session.Dismissed); // CLI closes these locally; nothing is persisted here.

        // Not a task: it never reads task messages and the snapshot never removes it.
        tab.Open();
        await vm.ShowTaskMessages();
        Assert.Empty(session.MessageReads);
        Assert.Same(tab.Rows, vm.TaskRows);
        vm.ShowMain();
        await session.PublishAsync(Done);
        Assert.Same(tab, Assert.Single(vm.TaskTabs));
    }

    [Theory]
    [InlineData("list")]
    [InlineData("turns")]
    public async Task RestoreFailureFallsBackToTheLiveFeed(string failure)
    {
        using var session = new Session(Snap("t", "child", "running"), Done)
        {
            Children = [Child("legacy"), Child("child", "t", "running")],
            ListError = failure == "list" ? new IOException("secret") : null,
            TurnsError = failure == "turns" ? new RpcException(new(StatusCode.NotFound, "secret")) : null
        };
        var vm = await Load(session);
        await Until(() => session.Delivered);
        var tab = Assert.Single(vm.TaskTabs);
        Assert.Equal("t", tab.Id);
        Assert.Equal(failure == "turns", tab.Saved);
        Assert.False(tab.Restored);
        Assert.False(vm.TaskFeedLost);
        Assert.DoesNotContain("secret", vm.Status);
    }

    [Fact]
    public async Task ChatSwitchDuringRestoreDiscardsTheResult()
    {
        using var session = new Session(Snap("t", "child", "running"), Done)
        {
            Children = [Child("child", "t", "running")],
            HoldList = new(TaskCreationOptions.RunContinuationsAsynchronously),
            Chats = ["parent", "other"]
        };
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        await Until(() => session.Listed.Count == 1);

        vm.Selected = vm.Chats.Single(c => c.Id == "other"); // not owned: no feed, no restore.
        session.HoldList.SetResult();
        await vm.TaskReader.WaitAsync(Timeout);

        Assert.Empty(vm.TaskTabs);
        Assert.Equal(0, session.Follows);
        Assert.Equal("other", vm.Selected?.Id);
    }

    [Fact]
    public async Task RejectedDismissKeepsTheTabWithoutReconcile()
    {
        using var session = new Session(Snap("t", "child", "running"), Done)
        {
            DismissError = new SubagentVisibilityRejectedException()
        };
        var vm = await Load(session);
        await Until(() => session.Delivered);
        var listed = session.Listed.Count;
        var tab = Assert.Single(vm.TaskTabs);

        tab.Close();

        await Until(() => vm.Status == "Tab close was rejected.");
        Assert.Same(tab, Assert.Single(vm.TaskTabs)); // no local change on a rejected write.
        Assert.False(vm.HasClosedTabs);
        Assert.Equal(["child"], session.Dismissed);
        Assert.Equal(listed, session.Listed.Count); // a rejection is definitive: no reconcile read.
    }

    [Fact]
    public async Task RejectedReopenHidesTheTabAgainWithoutReconcile()
    {
        using var session = new Session(Snap("t", "child", "running"), Done)
        {
            ReopenError = new SubagentVisibilityRejectedException()
        };
        var vm = await Load(session);
        await Until(() => session.Delivered);
        var tab = Assert.Single(vm.TaskTabs);
        tab.Close();
        await Until(() => session.Dismissed.Count == 1);
        var listed = session.Listed.Count;

        vm.ReopenTabs();
        tab.Open();

        await Until(() => vm.Status == "Tab reopen was rejected.");
        Assert.Empty(vm.TaskTabs);
        Assert.True(vm.HasClosedTabs);
        Assert.True(vm.MainVisible);
        Assert.False(tab.Restored);
        Assert.Equal(listed, session.Listed.Count);

        // A later, confirmed reopen still works.
        session.ReopenError = null;
        vm.ReopenTabs();
        await Until(() => session.Reopened.Count == 2);
        Assert.Same(tab, Assert.Single(vm.TaskTabs));
        Assert.True(tab.Restored);
    }

    internal static Agent.ContextTurn Turn(string role, string kind, string body, string tool = "") =>
        new() { Role = role, Kind = kind, Body = body, Preview = body, ToolName = tool };

    internal sealed class Session(params Agent.TaskSubscriptionEvent[] initial)
        : IAgentSession, ITurnSession, ITaskFeed, ISubagentVisibilitySession, ITaskMessages, ISubagentTranscripts
    {
        public string? PinnedConversation => "parent";
        public string[] Chats { get; init; } = ["parent"];
        public Agent.SubAgentConversation[] Children { get; set; } = [];
        public Dictionary<string, Agent.ContextTurn[]> Turns { get; } = new();
        public Exception? ListError, TurnsError, DismissError, ReopenError, MessagesError;
        public Agent.TaskMessage[] Messages { get; init; } = [];
        public TaskCompletionSource? HoldList;
        public int Follows;
        public bool Delivered;
        public List<string> Listed { get; } = [];
        public List<string> Dismissed { get; } = [];
        public List<string> Reopened { get; } = [];
        public List<(string Parent, string Child)> TurnReads { get; } = [];
        public List<string> MessageReads { get; } = [];
        private readonly Channel<(Agent.TaskSubscriptionEvent, TaskCompletionSource)> updates =
            Channel.CreateUnbounded<(Agent.TaskSubscriptionEvent, TaskCompletionSource)>();

        public async IAsyncEnumerable<Agent.TaskSubscriptionEvent> FollowTasksAsync(string parent,
            IReadOnlyDictionary<string, long> cursors, [EnumeratorCancellation] CancellationToken token)
        {
            Follows++;
            foreach (var item in initial) yield return item;
            Delivered = true;
            await foreach (var (item, seen) in updates.Reader.ReadAllAsync(token))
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

        public async Task<IReadOnlyList<Agent.SubAgentConversation>> ListAsync(string parent, CancellationToken token)
        {
            Listed.Add(parent);
            if (HoldList is { } hold) await hold.Task.WaitAsync(token);
            if (ListError != null) throw ListError;
            return parent == "parent" ? Children : [];
        }
        public Task<IReadOnlyList<Agent.ContextTurn>> ReadChildTurnsAsync(string parent, string child, CancellationToken token)
        {
            TurnReads.Add((parent, child));
            if (TurnsError != null) throw TurnsError;
            return Task.FromResult<IReadOnlyList<Agent.ContextTurn>>(Turns.GetValueOrDefault(child, []));
        }
        public Task<bool> DismissAsync(string child, CancellationToken token)
        {
            Dismissed.Add(child);
            return DismissError != null ? Task.FromException<bool>(DismissError) : Task.FromResult(true);
        }
        public Task<bool> ReopenAsync(string child, CancellationToken token)
        {
            Reopened.Add(child);
            return ReopenError != null ? Task.FromException<bool>(ReopenError) : Task.FromResult(true);
        }
        public Task<Agent.GetTaskMessagesResponse> ReadTaskMessagesAsync(string parent, string task, string child,
            CancellationToken token)
        {
            MessageReads.Add(child);
            if (MessagesError != null) return Task.FromException<Agent.GetTaskMessagesResponse>(MessagesError);
            return Task.FromResult(new Agent.GetTaskMessagesResponse { Messages = { Messages } });
        }
        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>(Chats.Select(id => new ChatSummary(id, id, "", "")).ToArray());
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) =>
            AsyncEnumerable.Empty<HistoryPage>();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() => updates.Writer.TryComplete();
    }
}

/// <summary>Wire-level ListSubAgents / Dismiss / Reopen / child-turn reads.</summary>
[Collection("Credential environment")]
public sealed class SubagentRestoreTransportTests
{
    [Theory]
    [InlineData(StatusCode.InvalidArgument, true)]
    [InlineData(StatusCode.PermissionDenied, true)]
    [InlineData(StatusCode.Unauthenticated, true)]
    [InlineData(StatusCode.FailedPrecondition, true)]
    [InlineData(StatusCode.Unimplemented, true)]
    [InlineData(StatusCode.Unavailable, false)]
    [InlineData(StatusCode.Internal, false)]
    public async Task TransportClassifiesVisibilityWriteOutcomes(StatusCode code, bool rejected)
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token,
            subagents: new([], DismissStatus: code, ReopenStatus: code));
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);
        foreach (var write in new Func<Task<bool>>[]
                 {
                     () => session.DismissAsync("child", timeout.Token), () => session.ReopenAsync("child", timeout.Token)
                 })
        {
            if (rejected) await Assert.ThrowsAsync<SubagentVisibilityRejectedException>(write);
            else Assert.False(await write());
        }
    }

    [Fact]
    public async Task TransportListsChildrenAndReadsChildTurnsWithoutResume()
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token, subagents: new(
            [SubagentRestoreTests.Child("child", "t", "running"), SubagentRestoreTests.Child("legacy")],
            Turns: [SubagentRestoreTests.Turn("assistant", "text", "Saved answer")]));
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);

        var children = await session.ListAsync("parent", timeout.Token);
        Assert.Equal(["child", "legacy"], children.Select(c => c.Id));
        Assert.Equal(("t", "running"), (children[0].TaskId, children[0].TaskStatus));
        var turns = await session.ReadChildTurnsAsync("parent", "legacy", timeout.Token);
        Assert.Equal("Saved answer", Assert.Single(turns).Body);
        Assert.True(await session.DismissAsync("child", timeout.Token));
        Assert.True(await session.ReopenAsync("child", timeout.Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.ReadChildTurnsAsync("parent", "parent", timeout.Token));

        Assert.Equal(["parent"], agent.SubagentLists.ToArray());
        Assert.Equal(["legacy"], agent.ChildTurnReads.ToArray());
        Assert.Equal(["child"], agent.SubagentDismissals.ToArray());
        Assert.Equal(["child"], agent.SubagentReopens.ToArray());
        // Hydration is a pure stored-turn read: no ResumeConversation/stream resume.
        Assert.DoesNotContain(agent.Calls, path => path.Contains("Resume", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TransportListFailureThrowsWithoutAgentText()
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token,
            subagents: new([], ListStatus: StatusCode.Unavailable));
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);
        var error = await Assert.ThrowsAsync<IOException>(() => session.ListAsync("parent", timeout.Token));
        Assert.DoesNotContain("fixture", error.Message);
    }

}
