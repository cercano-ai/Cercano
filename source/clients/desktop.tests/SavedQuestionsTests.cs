using System.Text.Json;
using Grpc.Core;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

[Collection("Credential environment")]
public sealed class SavedQuestionsTests : IAsyncLifetime
{
    private const string Own = "own", B = "saved-b", C = "saved-c";
    private readonly AgentSessionTests.CredentialEnvironment environment = new("1");
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
    private readonly string root = Directory.CreateTempSubdirectory("saved-questions-").FullName;
    private LoopbackAgent agent = null!;
    private AgentSession session = null!;
    private WorkspaceViewModel vm = null!;

    public async Task InitializeAsync()
    {
        agent = await LoopbackAgent.StartAsync(timeout.Token, true, viewer: new(new()
            { HostInstance = "fixture", Contract = "contract", SchemaVersion = 1 }),
            conversations: [new() { Id = Own, Title = "Own" }, new() { Id = B, Title = "B" }, new() { Id = C, Title = "C" }],
            inputs: new(new Wire.InputRequestState { ConversationId = Own, Snapshot = true }));
        var tokenFile = Path.Combine(root, "token");
        File.WriteAllText(tokenFile, new string('a', 64));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tokenFile, UnixFileMode.UserRead);
        var selection = Path.Combine(root, "owner.json");
        File.WriteAllText(selection, JsonSerializer.Serialize(new { Identity = new Wire.LifecycleIdentity
            { Host = "fixture", Contract = "contract", Schema = 1, Build = "a", Store = Path.Combine(root, "store") },
            Endpoint = agent.Address, TokenFile = tokenFile, Conversation = Own, Epoch = "current" }));
        session = await AgentSession.AttachPinnedAsync(selection, timeout.Token);
        vm = new();
        await vm.LoadAsync(session, agent.Address, timeout.Token);
        await vm.HistoryLoaded.WaitAsync(timeout.Token);
    }

    public async Task DisposeAsync()
    {
        await timeout.CancelAsync();
        session?.Dispose();
        if (agent != null) await agent.DisposeAsync();
        environment.Dispose();
        timeout.Dispose();
        Directory.Delete(root, true);
    }

    private static (StatusCode, Wire.InputRequestState?) Reply(string chat, params string[] ids) => (StatusCode.OK,
        new() { ConversationId = chat, Snapshot = true, Opened = { ids.Select(id =>
            new Wire.InputRequest { Id = id, Kind = "prose", Question = "Question " + id }) } });

    private async Task OpenAsync(string id)
    {
        vm.Selected = vm.Chats.Single(c => c.Id == id);
        await vm.HistoryLoaded.WaitAsync(timeout.Token);
    }

    private string[] Questions() => Enumerable.Range(0, vm.Transcript.Count).Select(i => vm.Transcript[i].Id)
        .Where(id => id.StartsWith("q:", StringComparison.Ordinal)).ToArray();

    [Fact]
    public async Task ReopeningShowsOnlyThatChatsCurrentQuestionsWithoutTakingControl()
    {
        var open = new[] { "one", "two" };
        agent.PendingQuestions = (chat, _) => Task.FromResult(chat == B ? Reply(B, open) : Reply(chat));
        await OpenAsync(B);
        Assert.Equal(["q:one", "q:two"], Questions());
        Assert.False(vm.NeedsInput(B));
        await OpenAsync(C);
        Assert.Empty(Questions());
        open = ["two"]; // "one" was answered elsewhere
        await OpenAsync(B);
        Assert.Equal(["q:two"], Questions());

        Assert.Equal([B, C, B], agent.PendingQuestionReads.Select(r => r.Chat));
        // The caller identifies its own chat and terminal, never the saved chat.
        Assert.All(agent.PendingQuestionReads, r =>
        {
            Assert.Equal(Own, r.Headers["cercano-conversation-id"]);
            Assert.Equal(agent.Terminals.Single(), r.Headers["cercano-terminal-attachment"]);
        });
        Assert.Equal(Own, Assert.Single(agent.AttachRequests).ConversationId);
        Assert.Equal(Own, session.PinnedConversation);
        Assert.Empty(agent.OwnerSendRequests);
        Assert.Empty(agent.AcquireCalls);
    }

    [Theory]
    [InlineData(StatusCode.PermissionDenied, "Could not check this chat for pending questions.")]
    [InlineData(StatusCode.Unauthenticated, "Could not check this chat for pending questions.")]
    [InlineData(StatusCode.FailedPrecondition, "Saved chat")]
    [InlineData(StatusCode.Unimplemented, "Saved chat")] // older agent
    public async Task RefusedReadShowsNoQuestionsAndKeepsHistoryUsable(StatusCode status, string shown)
    {
        agent.PendingQuestions = (_, _) => Task.FromResult<(StatusCode, Wire.InputRequestState?)>((status, null));
        await OpenAsync(B);
        Assert.Single(agent.PendingQuestionReads);
        Assert.Empty(Questions());
        Assert.Equal(shown, vm.Status);
        Assert.False(vm.CanCheckHistory);
        Assert.Single(agent.AttachRequests);
    }

    [Fact]
    public async Task ReplyForAnotherChatIsRejected()
    {
        agent.PendingQuestions = (_, _) => Task.FromResult(Reply(C, "foreign"));
        await OpenAsync(B);
        Assert.Empty(Questions());
        Assert.Equal("Could not check this chat for pending questions.", vm.Status);
    }

    [Fact]
    public async Task LateReplyAfterSwitchingIsDropped()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstB = true;
        agent.PendingQuestions = async (chat, token) =>
        {
            if (chat != B) return Reply(chat, "c");
            if (!firstB) return Reply(B, "current");
            firstB = false;
            started.SetResult();
            await release.Task.WaitAsync(token);
            return Reply(B, "stale");
        };
        vm.Selected = vm.Chats.Single(c => c.Id == B);
        var late = vm.HistoryLoaded;
        await started.Task.WaitAsync(timeout.Token);
        await OpenAsync(C);
        await OpenAsync(B); // same chat again, but a newer set of rows
        release.SetResult();
        await late.WaitAsync(timeout.Token);
        Assert.Equal(["q:current"], Questions());
        await OpenAsync(C);
        Assert.Equal(["q:c"], Questions());
    }
}
