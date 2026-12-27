using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Grpc.Core;
using Xunit;

namespace Cercano.Desktop.Tests;

public class WorkspaceTaskStopTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    [Theory]
    [InlineData(null, "parent", "running", true, "child")]
    [InlineData("parent", "other", "running", true, "child")]
    [InlineData("parent", "parent", "running", false, "child")]
    [InlineData("parent", "parent", "stopped", true, "child")]
    [InlineData("parent", "parent", "running", true, "")]
    [InlineData("parent", "parent", "running", true, "parent")]
    public async Task IneligibleTabsCannotEvenAskForConfirmation(string? pin, string parent, string status,
        bool supported, string child)
    {
        // Replay never opens a tab for a terminal task (terminal parity), so a
        // terminal status reaches an existing live tab; stopped tabs stay visible.
        var terminal = status != "running";
        using var feed = new Feed(pin, Snapshot(parent, terminal ? "running" : status, supported, child));
        var vm = await OpenAsync(feed);
        if (terminal) await feed.PublishAsync(new() { Task = Snapshot(parent, status, supported, child) });
        await feed.CompleteSnapshotAsync();
        if (terminal) Assert.Single(vm.TaskTabs);
        Assert.False(vm.CanStopTask);
        await vm.RequestTaskStopAsync((_, _) => throw new InvalidOperationException("Unexpected confirmation"));
        Assert.Empty(feed.Requests);
    }

    [Theory]
    [InlineData("requested", "Stop requested · see task status for outcome")]
    [InlineData("declined", "Stop was not requested.")]
    [InlineData("unavailable", "Stop request was not confirmed. Check task status.")]
    [InlineData("unimplemented", "Stop request was not confirmed. Check task status.")]
    public async Task ExactConfirmedRequestIsSentOnceWithoutChangingLifecycle(string outcome, string feedback)
    {
        using var feed = new Feed("parent", Snapshot());
        var vm = await OpenAsync(feed);
        var tab = Assert.Single(vm.TaskTabs);
        Assert.False(vm.CanStopTask);
        await feed.CompleteSnapshotAsync();
        Assert.True(vm.CanStopTask);
        await vm.RequestTaskStopAsync((_, _) => Task.FromResult(false));
        Assert.Empty(feed.Requests);

        var confirming = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopping = vm.RequestTaskStopAsync((target, _) =>
        {
            Assert.Equal(new TaskStopTarget("parent", "task", "child", tab.Number), target);
            return confirming.Task;
        });
        await vm.RequestTaskStopAsync((_, _) => throw new InvalidOperationException("Duplicate confirmation"));
        Assert.Empty(feed.Requests);
        confirming.SetResult(true);
        var request = await feed.Sent.Task.WaitAsync(Timeout);
        Assert.Equal(("parent", "task", "child"), (request.ParentId, request.TaskId, request.ChildId));
        await vm.RequestTaskStopAsync((_, _) => throw new InvalidOperationException("Duplicate submission"));
        if (outcome is "unavailable" or "unimplemented")
            feed.Response.SetException(new RpcException(new(outcome == "unavailable"
                ? StatusCode.Unavailable : StatusCode.Unimplemented, "private detail")));
        else feed.Response.SetResult(new() { Requested = outcome == "requested" });
        await stopping.WaitAsync(Timeout);
        Assert.Equal(feedback, vm.TaskStopStatus);
        Assert.Same(tab, vm.ActiveTask);
        Assert.Contains("running", tab.Label);

        tab.Close();
        Assert.True(vm.MainVisible);
        Assert.Null(vm.TaskStopStatus);
        Assert.False(feed.FeedToken.IsCancellationRequested);
        vm.ReopenTabs();
        tab.Open();
        Assert.False(vm.CanStopTask);
        await vm.RequestTaskStopAsync((_, _) => throw new InvalidOperationException("Unexpected retry"));
        Assert.Single(feed.Requests);
    }

    [Theory]
    [InlineData("switch")]
    [InlineData("parent")]
    [InlineData("child")]
    [InlineData("close")]
    [InlineData("terminal")]
    [InlineData("capability")]
    [InlineData("lost")]
    [InlineData("lifetime")]
    public async Task StaleConfirmationCannotSubmitEvenIfUserAccepts(string change)
    {
        using var feed = new Feed("parent", Snapshot());
        var vm = await OpenAsync(feed);
        var tab = Assert.Single(vm.TaskTabs);
        await feed.CompleteSnapshotAsync();
        var approval = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken confirmation = default;
        var stopping = vm.RequestTaskStopAsync((_, token) =>
        {
            confirmation = token;
            return approval.Task;
        });
        switch (change)
        {
            case "switch": vm.ShowMain(); tab.Open(); break;
            case "parent": vm.Selected = null; break;
            case "child":
                feed.ReplaceChild();
                await vm.TaskReader.WaitAsync(Timeout);
                Assert.True(vm.TaskFeedLost);
                break;
            case "close": tab.Close(); vm.ReopenTabs(); tab.Open(); break;
            case "terminal":
                await feed.PublishAsync(new() { Task = Snapshot(status: "completed") });
                Assert.False(vm.CanStopTask);
                break;
            case "capability":
                await feed.PublishAsync(new() { Task = Snapshot(supported: false) });
                await feed.PublishAsync(new() { Task = Snapshot() });
                break;
            case "lost":
                feed.End();
                await vm.TaskReader.WaitAsync(Timeout);
                Assert.True(vm.TaskFeedLost);
                break;
            case "lifetime": feed.Cancel(); break;
        }
        Assert.True(confirmation.IsCancellationRequested);
        approval.SetResult(true);
        await stopping.WaitAsync(Timeout);
        Assert.Empty(feed.Requests);
        if (change is "parent" or "child" or "terminal" or "lost" or "lifetime") Assert.False(vm.CanStopTask);
    }

    private static async Task<WorkspaceViewModel> OpenAsync(Feed feed)
    {
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(feed, "fake", feed.Lifetime);
        vm.Selected = Assert.Single(vm.Chats);
        var tab = Assert.Single(vm.TaskTabs);
        Assert.False(vm.CanStopTask);
        tab.Open();
        return vm;
    }

    private static Agent.TaskLifecycleSnapshot Snapshot(string parent = "parent", string status = "running",
        bool supported = true, string child = "child") => new()
    {
        ParentId = parent, TaskId = "task", ChildId = child, Status = status, SupportsOwnedStop = supported
    };

    private sealed class Feed(string? pin, Agent.TaskLifecycleSnapshot initial) : IAgentSession, ITurnSession, ITaskFeed, IOwnedTaskStop
    {
        private readonly CancellationTokenSource lifetime = new();
        private readonly Channel<(Agent.TaskSubscriptionEvent Event, TaskCompletionSource Seen)> updates =
            Channel.CreateUnbounded<(Agent.TaskSubscriptionEvent, TaskCompletionSource)>();
        public CancellationToken Lifetime => lifetime.Token;
        public CancellationToken FeedToken { get; private set; }
        public string? PinnedConversation => pin;
        public List<Agent.StopOwnedTaskRequest> Requests { get; } = [];
        public TaskCompletionSource<Agent.StopOwnedTaskRequest> Sent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<Agent.StopOwnedTaskResponse> Response { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<Agent.StopOwnedTaskResponse> StopOwnedTaskAsync(Agent.StopOwnedTaskRequest request, CancellationToken token)
        {
            Requests.Add(request);
            Sent.TrySetResult(request);
            return Response.Task;
        }
        public async IAsyncEnumerable<Agent.TaskSubscriptionEvent> FollowTasksAsync(string parent,
            IReadOnlyDictionary<string, long> cursors, [EnumeratorCancellation] CancellationToken token)
        {
            FeedToken = token;
            yield return new() { Task = initial };
            await foreach (var (item, seen) in updates.Reader.ReadAllAsync(token))
            {
                yield return item;
                seen.SetResult();
            }
        }
        public Task CompleteSnapshotAsync() => PublishAsync(new() { SnapshotComplete = true });
        public async Task PublishAsync(Agent.TaskSubscriptionEvent item)
        {
            var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await updates.Writer.WriteAsync((item, seen));
            await seen.Task.WaitAsync(Timeout);
        }
        public void ReplaceChild() => updates.Writer.TryWrite((new() { Task = Snapshot(child: "replacement") }, new()));
        public void End() => updates.Writer.TryComplete();
        public void Cancel() => lifetime.Cancel();
        public void Dispose() { Cancel(); lifetime.Dispose(); }
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ChatSummary>>([new("parent", "Parent", "", "")]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => AsyncEnumerable.Empty<HistoryPage>();
        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token) => throw new NotSupportedException();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
    }
}
