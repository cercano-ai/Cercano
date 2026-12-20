using System.Runtime.CompilerServices;
using Grpc.Core;
using Xunit;

namespace Cercano.Desktop.Tests;

[Collection("Credential environment")]
public sealed class ChatRenameTests
{
    [Fact]
    public async Task ConfirmedRenameUpdatesSidebarAndTitleWithoutReopeningSelectedChat()
    {
        using var session = new RenameSession();
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "fixture", CancellationToken.None);
        var chat = vm.Chats.First();
        vm.Selected = chat;
        vm.Draft = "keep the draft";
        var rows = vm.Transcript;
        var loaded = vm.HistoryLoaded;
        await loaded;
        var notifications = new List<string?>();
        vm.PropertyChanged += (_, e) => notifications.Add(e.PropertyName);

        Assert.True(await vm.RenameAsync(chat, "  Revised  "));

        Assert.Equal((chat.Id, "Revised"), Assert.Single(session.Requests));
        var renamed = vm.Chats.First();
        Assert.Equal(chat with { Title = "Revised" }, renamed);
        Assert.Same(renamed, vm.Selected);
        Assert.Equal("Revised", vm.Title);
        Assert.Equal("Revised", vm.Sidebar.Single(e => e.Chat?.Id == chat.Id).Label);
        Assert.Equal("keep the draft", vm.Draft);
        Assert.Same(rows, vm.Transcript);
        Assert.Same(loaded, vm.HistoryLoaded);
        Assert.Equal(1, session.Reads);
        Assert.Contains(nameof(vm.Chats), notifications);
        Assert.Contains(nameof(vm.Sidebar), notifications);
        Assert.Contains(nameof(vm.Selected), notifications);
        Assert.Contains(nameof(vm.Title), notifications);
        Assert.DoesNotContain(nameof(vm.Draft), notifications);
        Assert.True(await vm.RenameAsync(chat, "Revised")); // Stale row, but already confirmed.
        Assert.Single(session.Requests);
    }

    [Fact]
    public async Task PendingRenameRejectsRepeatAndDoesNotUndoSelectionChange()
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var session = new RenameSession { Reply = () => completion.Task };
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "fixture", CancellationToken.None);
        var first = vm.Chats.First();
        var second = vm.Chats.Last();
        vm.Selected = first;
        vm.Draft = "first draft";
        var pending = vm.RenameAsync(first, "Changed");
        Assert.False(await vm.RenameAsync(first, "Repeated"));
        vm.Selected = second;
        vm.Draft = "second draft";
        completion.SetResult(true);

        Assert.True(await pending);
        Assert.Single(session.Requests);
        Assert.Same(second, vm.Selected);
        Assert.Equal("second draft", vm.Draft);
        vm.Selected = vm.Chats.First();
        Assert.Equal("Changed", vm.Title);
        Assert.Equal("first draft", vm.Draft);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedRenameDoesNotChangeChatStateAndShowsSafeError(bool rpcFailure)
    {
        using var session = new RenameSession
        {
            Reply = () => rpcFailure
                ? Task.FromException<bool>(new RpcException(new Status(StatusCode.PermissionDenied, "private agent detail")))
                : Task.FromResult(false)
        };
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "fixture", CancellationToken.None);
        var chat = vm.Chats.First();
        vm.Selected = chat;
        vm.Draft = "keep";
        var rows = vm.Transcript;
        var notifications = new List<string?>();
        vm.PropertyChanged += (_, e) => notifications.Add(e.PropertyName);

        Assert.False(await vm.RenameAsync(chat, "Other title"));

        Assert.Equal(nameof(vm.Status), Assert.Single(notifications));
        Assert.Equal("Could not confirm the chat rename.", vm.Status);
        Assert.Same(chat, vm.Chats.First());
        Assert.Same(chat, vm.Selected);
        Assert.Equal(chat.Title, vm.Sidebar.Single(e => e.Chat?.Id == chat.Id).Label);
        Assert.Equal("keep", vm.Draft);
        Assert.Same(rows, vm.Transcript);
        session.Reply = () => Task.FromResult(true);
        Assert.True(await vm.RenameAsync(chat, "Other title"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \t\n")]
    public async Task BlankTitleDoesNotReachSession(string title)
    {
        using var session = new RenameSession();
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "fixture", CancellationToken.None);
        Assert.False(await vm.RenameAsync(vm.Chats.First(), title));
        Assert.Equal("Enter a chat title.", vm.Status);
        Assert.Empty(session.Requests);
    }

    [Fact]
    public async Task ViewerRejectsRename()
    {
        var vm = new WorkspaceViewModel();
        await vm.WatchAsync(new EmptyViewer(), CancellationToken.None);
        Assert.False(await vm.RenameAsync(new("a", "First", "", ""), "Other title"));
        Assert.Equal("Read-only viewers cannot rename chats.", vm.Status);
        Assert.Equal("Terminal reply · read only", vm.Title);
    }

    [Fact]
    public async Task SessionUsesRenameRpcOnceAndHandlesUnsupportedAgent()
    {
        using var environment = new AgentSessionTests.CredentialEnvironment("1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var loopback = await LoopbackAgent.StartAsync(timeout.Token, credentialsDisabled: true);
        using var session = await AgentSession.AttachAsync(loopback.Address, timeout.Token);
        await Assert.ThrowsAnyAsync<ArgumentException>(() => session.RenameAsync("a", " ", timeout.Token));
        Assert.False(await session.RenameAsync("a", "Revised", timeout.Token));
        Assert.Single(loopback.Calls, path => path == "/agent.Agent/RenameConversation");
    }

    private sealed class RenameSession : IAgentSession, IChatRenameSession
    {
        public List<(string Id, string Title)> Requests { get; } = [];
        public Func<Task<bool>> Reply { get; set; } = () => Task.FromResult(true);
        public int Reads { get; private set; }
        public Task<bool> RenameAsync(string id, string title, CancellationToken token)
        {
            Requests.Add((id, title));
            return Reply();
        }
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("a", "First", "/project", "Recap"), new("b", "Second", "", "")]);
        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            Reads++;
            await Task.CompletedTask;
            yield break;
        }
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }

    private sealed class EmptyViewer : IReplyViewer
    {
        public async IAsyncEnumerable<Agent.StreamProcessResponse> Replies([EnumeratorCancellation] CancellationToken token)
        {
            await Task.CompletedTask;
            yield break;
        }
        public Task<Agent.GetConversationTurnsResponse> Snapshot(CancellationToken token) => throw new NotSupportedException();
    }
}
