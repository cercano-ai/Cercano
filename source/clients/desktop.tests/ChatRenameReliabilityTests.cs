using System.Runtime.CompilerServices;
using Xunit;

namespace Cercano.Desktop.Tests;

/// <summary>Rename silent failures and auto-title vs manual-title ordering. Synthetic fixtures only.</summary>
[Collection("Credential environment")]
public sealed class ChatRenameReliabilityTests
{
    [Fact]
    public async Task PendingRenameRejectsAnotherChatVisibly()
    {
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var session = new Session { Reply = () => gate.Task };
        var vm = await Load(session);
        var pending = vm.RenameAsync(vm.Chats.First(), "One");
        Assert.False(await vm.RenameAsync(vm.Chats.Last(), "Two"));
        Assert.Equal(WorkspaceViewModel.RenameBusy, vm.Status);
        gate.SetResult(true);
        Assert.True(await pending);
        Assert.Equal("Chat renamed.", vm.Status);
        Assert.Equal(["mine=One"], session.Requests);
    }

    [Fact]
    public async Task MissingChatReportsInsteadOfFailingSilently()
    {
        using var session = new Session();
        var vm = await Load(session);
        Assert.False(await vm.RenameAsync(new("gone", "Gone", "", ""), "X"));
        Assert.Equal(WorkspaceViewModel.RenameMissing, vm.Status);
        Assert.Empty(session.Requests);
    }

    [Fact]
    public async Task ReplacedSessionReportsAndKeepsNewInventory()
    {
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var session = new Session { Reply = () => gate.Task };
        var vm = await Load(session);
        var pending = vm.RenameAsync(vm.Chats.Last(), "Three");
        using var replacement = new Session();
        await vm.LoadAsync(replacement, "replacement", default);
        gate.SetResult(true);
        Assert.False(await pending);
        Assert.Equal(WorkspaceViewModel.RenameStale, vm.Status);
        Assert.Equal(["Owner chat", "Other chat"], vm.Chats.Select(c => c.Title));
    }

    [Fact]
    public async Task RecapRefreshAppliesTheAgentTitleToEveryCopy()
    {
        using var session = new Session();
        var vm = await Load(session);
        vm.Draft = "keep";
        var rows = vm.Transcript;
        var send = Send(vm);
        vm.Draft = "next";
        session.Reads[0].Result.SetResult(new("Fresh recap", "Agent title"));
        await send;
        Assert.Equal("Agent title", vm.Title);
        Assert.Equal("Agent title", vm.Selected!.Title);
        Assert.Equal("Agent title", vm.Sidebar.Single(e => e.Chat?.Id == "mine").Label);
        Assert.Equal("Agent title", vm.SidebarRecap.Title);
        Assert.Equal("Fresh recap", vm.Recap);
        Assert.Equal("next", vm.Draft);
        Assert.Same(rows, vm.Transcript);
        Assert.Equal("Other chat", vm.Chats.Single(c => c.Id == "other").Title);
    }

    [Fact]
    public async Task BlankAgentTitleKeepsTheCurrentTitle()
    {
        using var session = new Session();
        var vm = await Load(session);
        var send = Send(vm);
        session.Reads[0].Result.SetResult(new("Fresh recap", " "));
        await send;
        Assert.Equal("Owner chat", vm.Title);
        Assert.Equal("Fresh recap", vm.Recap);
    }

    [Fact]
    public async Task DelayedRecapTitleCannotOverwriteANewerManualRename()
    {
        using var session = new Session();
        var vm = await Load(session);
        var send = Send(vm);
        // The recap read is in flight when the user renames.
        Assert.True(await vm.RenameAsync(vm.Selected!, "Manual title"));
        session.Reads[0].Result.SetResult(new("Fresh recap", "Old auto title"));
        await send;
        Assert.Equal("Manual title", vm.Title);
        Assert.Equal("Manual title", vm.Sidebar.Single(e => e.Chat?.Id == "mine").Label);
        Assert.Equal("Fresh recap", vm.Recap);
    }

    [Fact]
    public async Task RecapTitleArrivingWhileManualRenameIsPendingLosesToIt()
    {
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var session = new Session();
        var vm = await Load(session);
        var send = Send(vm);
        session.Reply = () => gate.Task;
        var rename = vm.RenameAsync(vm.Selected!, "Manual title");
        session.Reads[0].Result.SetResult(new("Fresh recap", "Old auto title"));
        await send;
        Assert.Equal("Owner chat", vm.Title);
        gate.SetResult(true);
        Assert.True(await rename);
        Assert.Equal("Manual title", vm.Title);
    }

    [Fact]
    public async Task AgentSessionReadsRecapAndTitleTogether()
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token);
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);
        Assert.Equal(new ChatRefresh("Refreshed recap", "Server title"), await session.ReadChatAsync("fixture-chat", timeout.Token));
        Assert.Null(await session.ReadChatAsync("another-chat", timeout.Token));
    }

    private static async Task<WorkspaceViewModel> Load(Session session)
    {
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        await vm.HistoryLoaded;
        return vm;
    }

    private static Task Send(WorkspaceViewModel vm)
    {
        vm.Draft = "Message";
        return vm.Send().WaitAsync(TimeSpan.FromSeconds(3));
    }

    private sealed class Session : IAgentSession, ITurnSession, IChatRefreshSession, IChatRenameSession
    {
        public string? PinnedConversation => "mine";
        public List<string> Requests { get; } = [];
        public Func<Task<bool>> Reply { get; set; } = () => Task.FromResult(true);
        public List<(string Id, TaskCompletionSource<ChatRefresh?> Result)> Reads { get; } = [];

        public Task<ChatRefresh?> ReadChatAsync(string id, CancellationToken token)
        {
            var result = new TaskCompletionSource<ChatRefresh?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Reads.Add((id, result));
            return result.Task;
        }

        public Task<bool> RenameAsync(string id, string title, CancellationToken token)
        {
            Requests.Add($"{id}={title}");
            return Reply();
        }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("mine", "Owner chat", "", "Initial recap"), new("other", "Other chat", "", "")]);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.CompletedTask;
            yield break;
        }

        public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.CompletedTask;
            yield return new() { FinalResponse = new() { Output = "Reply" } };
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
