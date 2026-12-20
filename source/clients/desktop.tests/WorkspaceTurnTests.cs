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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyHydratedOwnerCanSend(bool listed)
    {
        using var session = new Controlled { PinnedConversation = "mine", Listed = listed };
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        await vm.HistoryLoaded;
        Assert.Equal("mine", vm.Selected?.Id);
        vm.Draft = "draft";
        Assert.True(vm.CanSend);
        vm.Selected = vm.Chats.Single(c => c.Id == "other");
        await vm.HistoryLoaded;
        vm.Draft = "not sent";
        await vm.Send();
        Assert.Equal(0, session.Calls);
        session.Fail = true;
        vm.NewChat();
        await vm.HistoryLoaded;
        Assert.Equal("draft", vm.Draft);
        Assert.False(vm.CanSend);
    }

    private sealed class Controlled : IAgentSession, ITurnSession
    {
        public TaskCompletionSource End { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls { get; private set; }
        public CancellationToken Token { get; private set; }
        public string? PinnedConversation { get; init; }
        public bool Listed { get; init; }
        public bool Fail { get; set; }
        public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            [EnumeratorCancellation] CancellationToken token)
        {
            Calls++;
            Token = token;
            yield return new() { TokenDelta = new() { Content = "partial" } };
            await End.Task.WaitAsync(token); // EOF without a final response is ambiguous.
        }
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ChatSummary>>(
            PinnedConversation == null ? [] : Listed ? [new("mine", "Own", "", ""), new("other", "Other", "", "")] : [new("other", "Other", "", "")]);
        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            if (Fail) throw new IOException();
            yield break;
        }
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
