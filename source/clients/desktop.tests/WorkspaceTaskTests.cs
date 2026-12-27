using System.Runtime.CompilerServices;
using Xunit;

namespace Cercano.Desktop.Tests;

public class WorkspaceTaskTests
{
    [Fact]
    public async Task LocalCloseKeepsProgressAndRetryUsesCursor()
    {
        using var feed = new Feed();
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(feed, "local", default);
        vm.Selected = Assert.Single(vm.Chats);
        vm.Draft = "keep";
        var tab = Assert.Single(vm.TaskTabs);
        tab.Open();
        Assert.False(vm.ShowComposer);
        Assert.False(vm.CanSend);
        tab.Close();
        Assert.True(vm.MainVisible);
        Assert.Empty(vm.TaskTabs);
        Assert.False(feed.Token.IsCancellationRequested);
        feed.Next.SetResult();
        await vm.TaskReader.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(vm.TaskFeedLost);
        Assert.Empty(vm.TaskTabs);
        vm.ReopenTabs();
        Assert.Same(tab, Assert.Single(vm.TaskTabs));
        Assert.Equal(2, tab.Rows.Count);
        vm.RetryTasks();
        Assert.Equal(1, feed.Cursor);
        Assert.Equal(2, tab.Rows.Count);
        Assert.Contains("interrupted", tab.Label);
        Assert.False(vm.TaskFeedLost);
        Assert.Equal("keep", vm.Draft);
        vm.NewChat();
        await vm.TaskReader.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(feed.Token.IsCancellationRequested);
        tab.Open();
        Assert.True(vm.MainVisible);
    }

    [Theory]
    [InlineData("success")]
    [InlineData("late")]
    [InlineData("old")]
    [InlineData("denied")]
    public async Task SavedMessagesStaySeparateFromProgress(string scenario)
    {
        using var feed = new Feed();
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(feed, "local", default);
        vm.Selected = Assert.Single(vm.Chats);
        var tab = Assert.Single(vm.TaskTabs);
        tab.Open();
        var read = vm.ShowTaskMessages();
        await vm.ShowTaskMessages();
        Assert.Equal(1, feed.Reads);
        if (scenario == "late")
        {
            tab.Close();
            Assert.True(feed.ReadToken.IsCancellationRequested);
            vm.ReopenTabs();
            tab.Open();
        }
        if (scenario is "old" or "denied")
            feed.Messages.SetException(new Grpc.Core.RpcException(new(scenario == "old" ?
                Grpc.Core.StatusCode.Unimplemented : Grpc.Core.StatusCode.PermissionDenied, "private detail")));
        else feed.Messages.SetResult(new() { Truncated = true, Messages = {
            new Agent.TaskMessage { Role = "assistant", Text = "answer" },
            new Agent.TaskMessage { Role = "reasoning", Text = "hidden" } } });
        await read;
        if (scenario == "late") Assert.Same(tab.Rows, vm.TaskRows);
        else if (scenario == "success")
        {
            Assert.Equal(2, vm.TaskRows!.Count);
            Assert.Equal("answer", vm.TaskRows[1].Text);
        }
        else Assert.Equal(scenario == "old" ? "This agent supports task progress only." :
            "Could not read saved task messages.", vm.TaskRows![0].Text);
        vm.ShowProgress();
        Assert.Same(tab.Rows, vm.TaskRows);
        Assert.False(feed.Token.IsCancellationRequested);
        vm.NewChat();
        await vm.TaskReader.WaitAsync(TimeSpan.FromSeconds(3));
    }

    private sealed class Feed : IAgentSession, ITaskFeed, ITaskMessages
    {
        public TaskCompletionSource<Agent.GetTaskMessagesResponse> Messages { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken ReadToken;
        public int Reads;
        public Task<Agent.GetTaskMessagesResponse> ReadTaskMessagesAsync(string parent, string task, string child, CancellationToken token)
        {
            Assert.Equal(("a", "t", "child"), (parent, task, child));
            Reads++;
            ReadToken = token;
            return Messages.Task;
        }
        public TaskCompletionSource Next { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long Cursor;
        public CancellationToken Token;
        public async IAsyncEnumerable<Agent.TaskSubscriptionEvent> FollowTasksAsync(string parent,
            IReadOnlyDictionary<string,long> cursors, [EnumeratorCancellation] CancellationToken token)
        {
            Token = token;
            Cursor = cursors.GetValueOrDefault("t");
            yield return new() { Task = new() { TaskId = "t", ChildId = "child", Task = "Read", Status = Cursor == 0 ? "running" : "interrupted" } };
            yield return new() { SnapshotComplete = true };
            await Next.Task.WaitAsync(token);
            yield return new() { Progress = new() { TaskId = "t", ChildId = "child", Sequence = 1, Kind = "model_response", PayloadJson = """{"blocks":[{"type":"text","text":"Reading the file."}]}""" } };
            if (Cursor != 0) await Task.Delay(Timeout.Infinite, token);
        }
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ChatSummary>>([new("a", "A", "", "")]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => AsyncEnumerable.Empty<HistoryPage>();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
