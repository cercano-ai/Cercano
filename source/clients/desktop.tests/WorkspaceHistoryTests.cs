using Xunit;
using System.Runtime.CompilerServices;

namespace Cercano.Desktop.Tests;

public sealed class WorkspaceHistoryTests
{
    [Fact]
    public async Task SwitchingChatsCancelsOnlyOldReadAndIgnoresLatePages()
    {
        using var agent = new DelayedSession();
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(agent, "local", CancellationToken.None);
        vm.Selected = vm.Chats.First();
        vm.Draft = "keep";
        var old = vm.HistoryLoaded;
        var oldRows = vm.Transcript;
        vm.Selected = vm.Chats.Last();
        await vm.HistoryLoaded;
        Assert.True(agent.FirstToken.IsCancellationRequested);
        agent.Resume.SetResult();
        await old;
        Assert.Equal(0, oldRows.Count);
        Assert.Empty(vm.Transcript.DevWorkDir);
        Assert.Equal(2, vm.Transcript.Count);
        Assert.Equal("b-user", vm.Transcript[0].Id);
        Assert.Equal("b-answer", vm.Transcript[1].Id);
        Assert.Equal("", vm.Draft);
        vm.Selected = vm.Chats.First();
        await vm.HistoryLoaded;
        Assert.Equal("keep", vm.Draft);
        Assert.Equal(Environment.CurrentDirectory, vm.Transcript.DevWorkDir);
        vm.NewChat();
        Assert.Empty(vm.Transcript.DevWorkDir);
        Assert.Equal(0, vm.Transcript.Count);
    }

    private sealed class DelayedSession : IAgentSession
    {
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken FirstToken { get; private set; }
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("a", "First", "", ""), new("b", "Second", "", "")]);
        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            if (id == "a")
            {
                FirstToken = token;
                await Resume.Task;
            }
            yield return new(false, [new() { Id = id + "-answer", Role = "assistant", Content = "reply" }], id == "a" ? Environment.CurrentDirectory : "");
            yield return new(true, [new() { Id = id + "-user", Role = "user", Content = "prompt" }]);
        }
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
