using System.Runtime.CompilerServices;
using Xunit;

namespace Cercano.Desktop.Tests;

public sealed class WorkspaceTurnTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SwitchingKeepsTurnAndOnlyExplicitStopCancels(bool stop)
    {
        using var session = new Controlled();
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        vm.Draft = "one";
        var pending = vm.Send();
        var chat = Assert.Single(vm.Chats);
        Assert.True(vm.CanStop);
        vm.Draft = "two";
        await vm.Send();
        Assert.Equal(1, session.Calls);
        vm.NewChat();
        vm.Stop();
        Assert.False(session.Token.IsCancellationRequested);
        vm.Selected = chat;
        Assert.Equal("two", vm.Draft);
        Assert.Equal("partial", vm.Transcript[1].Text);
        if (stop) vm.Stop();
        else session.End.SetResult();
        await pending.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(stop, session.Token.IsCancellationRequested);
        Assert.False(vm.CanStop);
        Assert.False(vm.CanSend);
        Assert.Equal(TranscriptKind.Warning, vm.Transcript[2].Kind);
        Assert.Equal(1, session.Calls);
    }

    private sealed class Controlled : IAgentSession, ITurnSession
    {
        public TaskCompletionSource End { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls { get; private set; }
        public CancellationToken Token { get; private set; }
        public string? PinnedConversation => null;
        public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            [EnumeratorCancellation] CancellationToken token)
        {
            Calls++;
            Token = token;
            yield return new() { TokenDelta = new() { Content = "partial" } };
            await End.Task.WaitAsync(token); // EOF without a final response is ambiguous.
        }
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ChatSummary>>([]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => throw new NotSupportedException();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
