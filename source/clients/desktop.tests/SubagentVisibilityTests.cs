using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Grpc.Core;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

/// <summary>Persisted sub-agent tab visibility — terminal parity
/// (source/clients/cli/internal/ui/tab_visibility.go).</summary>
public sealed class SubagentVisibilityTests
{
    private static Task UntilAsync(Func<bool> condition) =>
        UntilAsync(condition, TimeSpan.FromSeconds(3));

    private static async Task UntilAsync(Func<bool> condition, TimeSpan limit)
    {
        var deadline = DateTime.UtcNow + limit;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline) return;
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task ClosingATabPersistsOneDismissalAndStaysLocal()
    {
        using var feed = new Feed();
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(feed, "local", default);
        vm.Selected = Assert.Single(vm.Chats);
        feed.ForgetRestoreRead(); // resume restore (restoreSubAgentTabs) lists once before the feed opens.
        var tab = Assert.Single(vm.TaskTabs);

        tab.Close();

        Assert.Empty(vm.TaskTabs);
        Assert.True(vm.MainVisible);
        Assert.False(feed.Token.IsCancellationRequested); // close never cancels the feed.
        await UntilAsync(() => feed.DismissCalls == 1);
        Assert.Equal(["child"], feed.Dismissed);
        Assert.DoesNotContain("not confirmed", vm.Status);
        Assert.Equal(0, feed.ListCalls); // confirmed write needs no reconcile read.
        Assert.Equal(0, feed.ReopenCalls);

        tab.Close(); // double close: local state already hidden, nothing more persisted.
        await Task.Delay(200); // bounded wait for any unintended second call.
        Assert.Equal(1, feed.DismissCalls);

        vm.NewChat();
        await vm.TaskReader.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task ReopenTabsPersistsOneReopenAndReopensLocally()
    {
        using var feed = new Feed();
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(feed, "local", default);
        vm.Selected = Assert.Single(vm.Chats);
        feed.ForgetRestoreRead(); // resume restore (restoreSubAgentTabs) lists once before the feed opens.
        Assert.Single(vm.TaskTabs).Close();
        await UntilAsync(() => feed.DismissCalls == 1);
        Assert.True(vm.MainVisible);

        vm.ReopenTabs();

        var tab = Assert.Single(vm.TaskTabs);
        Assert.Same(Assert.Single(vm.TaskTabs), tab); // the tab always reopens locally first.
        await UntilAsync(() => feed.ReopenCalls == 1);
        Assert.Equal(["child"], feed.Reopened);
        Assert.Equal(1, feed.DismissCalls);
        Assert.Equal(0, feed.ListCalls);
        Assert.DoesNotContain("not confirmed", vm.Status);

        vm.NewChat();
        await vm.TaskReader.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task UnconfirmedReopenReconcilesOnceThenReportsFixedStatus()
    {
        using var feed = new Feed { ReopenResult = false };
        feed.ListSequence = [new List<Agent.SubAgentConversation>()];
        // The reconcile read (the only list call) omits the child, so the
        // reopen stays unconfirmed and a fixed status is reported.
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(feed, "local", default);
        vm.Selected = Assert.Single(vm.Chats);
        feed.ForgetRestoreRead(); // resume restore (restoreSubAgentTabs) lists once before the feed opens.
        Assert.Single(vm.TaskTabs).Close();
        await UntilAsync(() => feed.DismissCalls == 1);
        Assert.True(vm.MainVisible);

        vm.ReopenTabs();
        Assert.Single(vm.TaskTabs); // the tab still reopens locally first.

        await UntilAsync(() => vm.Status == "Tab reopen was not confirmed.");
        Assert.Equal(1, feed.ReopenCalls); // one write, never retried,
        Assert.Equal(1, feed.ListCalls);   // plus exactly one reconcile read.
        Assert.Equal(["a"], feed.Listed);
        Assert.Equal(1, feed.DismissCalls);
        Assert.Single(vm.TaskTabs); // the reopen result does not depend on confirmation.
        Assert.DoesNotContain("secret", vm.Status);

        vm.NewChat();
        await vm.TaskReader.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task UnconfirmedDismissReconcilesOnceThenReportsFixedStatus()
    {
        using var feed = new Feed { DismissResult = false }; // write failed; reconcile still lists the child.
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(feed, "local", default);
        vm.Selected = Assert.Single(vm.Chats);
        feed.ForgetRestoreRead(); // resume restore (restoreSubAgentTabs) lists once before the feed opens.
        Assert.Single(vm.TaskTabs).Close();
        Assert.Empty(vm.TaskTabs);

        await UntilAsync(() => vm.Status == "Tab close was not confirmed.");

        Assert.Equal(1, feed.DismissCalls);   // one write, never retried,
        Assert.Equal(1, feed.ListCalls);      // plus exactly one reconcile read.
        Assert.Equal(["a"], feed.Listed); // the reconcile read used the parent conversation id.
        Assert.Equal(0, feed.ReopenCalls);
        Assert.Empty(vm.TaskTabs); // the tab stays hidden locally either way.
        Assert.DoesNotContain("secret", vm.Status); // agent error text never surfaces.

        vm.NewChat();
        await vm.TaskReader.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task UncertainDismissThatReconcilesStaysSilent()
    {
        using var feed = new Feed { DismissError = new RpcException(new Status(StatusCode.Unavailable, "secret-detail")) };
        feed.ListSequence = [new List<Agent.SubAgentConversation>()];
        // The reconcile read (the only list call) shows the child gone, so the
        // dismissal is confirmed and no status is reported.
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(feed, "local", default);
        vm.Selected = Assert.Single(vm.Chats);
        feed.ForgetRestoreRead(); // resume restore (restoreSubAgentTabs) lists once before the feed opens.
        Assert.Single(vm.TaskTabs).Close();

        await UntilAsync(() => feed.ListCalls == 1);
        await Task.Delay(200); // bounded wait for the fire-and-forget continuation.
        Assert.Equal(1, feed.DismissCalls);
        Assert.Equal(1, feed.ListCalls);
        Assert.Equal(0, feed.ReopenCalls);
        Assert.DoesNotContain("not confirmed", vm.Status);
        Assert.DoesNotContain("secret", vm.Status);

        vm.NewChat();
        await vm.TaskReader.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task SwitchingChatsCancelsAPendingDismissWithoutReconcile()
    {
        using var feed = new Feed { HangDismiss = true };
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(feed, "local", default);
        vm.Selected = Assert.Single(vm.Chats);
        feed.ForgetRestoreRead(); // resume restore (restoreSubAgentTabs) lists once before the feed opens.
        Assert.Single(vm.TaskTabs).Close();
        await UntilAsync(() => feed.DismissCalls == 1);
        var observed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registered = feed.Token.Register(() => observed.TrySetResult(true));

        vm.NewChat(); // cancels the feed token, which cancels the pending write.
        Assert.True(await observed.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        await vm.TaskReader.WaitAsync(TimeSpan.FromSeconds(3));
        await Task.Delay(200); // bounded wait for the cancelled continuation to drain.

        Assert.Equal(1, feed.DismissCalls); // no second write,
        Assert.Equal(0, feed.ListCalls);   // and no reconcile read.
        Assert.Equal(0, feed.ReopenCalls);
        Assert.DoesNotContain("not confirmed", vm.Status); // cancelled is not reported as failure.
    }

    [Fact]
    public async Task ViewerSessionsNeverPersistVisibility()
    {
        using var feed = new Feed();
        var vm = new WorkspaceViewModel();
        await vm.WatchAsync(feed, CancellationToken.None);

        Assert.True(vm.Viewing);
        Assert.Empty(vm.TaskTabs);
        vm.ReopenTabs(); // nothing selected: nothing to persist.

        await Task.Delay(200); // bounded wait; no call may happen in viewer mode.
        Assert.Equal(0, feed.ListCalls);
        Assert.Equal(0, feed.DismissCalls);
        Assert.Equal(0, feed.ReopenCalls);
    }

    private sealed class Feed : IAgentSession, ITaskFeed, ISubagentVisibilitySession, IReplyViewer
    {
        public readonly TaskCompletionSource Next = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken Token;

        public int ListCalls, DismissCalls, ReopenCalls;
        public readonly ConcurrentQueue<string> Listed = new(), Dismissed = new(), Reopened = new();
        public IReadOnlyList<Agent.SubAgentConversation> ListResult =
        [
            new Agent.SubAgentConversation { Id = "child", ParentId = "a", Title = "Child", TaskId = "t", TaskStatus = "running" }
        ];
        public IReadOnlyList<IReadOnlyList<Agent.SubAgentConversation>>? ListSequence;
        public Exception? ListError, DismissError;
        public bool DismissResult = true, ReopenResult = true, HangDismiss;

        public void ForgetRestoreRead()
        {
            Assert.Equal(1, ListCalls);
            Assert.Equal(["a"], Listed);
            ListCalls = 0;
            Listed.Clear();
        }

        public Task<IReadOnlyList<Agent.SubAgentConversation>> ListAsync(string parent, CancellationToken token)
        {
            Listed.Enqueue(parent);
            var call = ListCalls++;
            if (ListError != null) return Task.FromException<IReadOnlyList<Agent.SubAgentConversation>>(ListError);
            // The restore read always sees the default list; sequences script reconcile reads.
            var reconcile = DismissCalls + ReopenCalls == 0 ? -1 : call;
            var result = ListSequence is { } sequence && reconcile >= 0 && reconcile < sequence.Count
                ? sequence[reconcile] : ListResult;
            return Task.FromResult(result);
        }

        public Task<bool> DismissAsync(string conversation, CancellationToken token)
        {
            DismissCalls++;
            Dismissed.Enqueue(conversation);
            if (DismissError != null) return Task.FromException<bool>(DismissError);
            if (HangDismiss) return Next.Task.ContinueWith(_ => DismissResult, token,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return Task.FromResult(DismissResult);
        }

        public Task<bool> ReopenAsync(string conversation, CancellationToken token)
        {
            ReopenCalls++;
            Reopened.Enqueue(conversation);
            return Task.FromResult(ReopenResult);
        }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("a", "A", "", "")]);

        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) =>
            AsyncEnumerable.Empty<HistoryPage>();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }

        public async IAsyncEnumerable<Agent.TaskSubscriptionEvent> FollowTasksAsync(string parent,
            IReadOnlyDictionary<string, long> cursors, [EnumeratorCancellation] CancellationToken token)
        {
            Token = token;
            yield return new Agent.TaskSubscriptionEvent
            {
                Task = new Agent.TaskLifecycleSnapshot
                {
                    TaskId = "t", ChildId = "child", ParentId = parent, Task = "Read",
                    Status = cursors.GetValueOrDefault("t") == 0 ? "running" : "interrupted"
                }
            };
            yield return new Agent.TaskSubscriptionEvent { SnapshotComplete = true };
            await Next.Task.WaitAsync(token);
        }

        public Task<Agent.GetConversationTurnsResponse> Snapshot(CancellationToken token) =>
            Task.FromResult(new Agent.GetConversationTurnsResponse());
        public async IAsyncEnumerable<Agent.StreamProcessResponse> Replies([EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield break;
        }
    }
}
