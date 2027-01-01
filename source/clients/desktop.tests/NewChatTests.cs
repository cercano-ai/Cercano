using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Google.Protobuf;
using Grpc.Core;
using Xunit;
using Wire = global::Agent;
using Kind = global::Agent.NewChatDestinationKind;

namespace Cercano.Desktop.Tests;

[Collection("Credential environment")]
public sealed class NewChatTests
{
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";
    private const string Args = """{"effort":"big-change","goal":"Ship it"}""";
    private static readonly ByteString Proof = ByteString.CopyFrom(Enumerable.Range(0, 32).Select(i => (byte)i).ToArray());

    private static Wire.ExecuteInNewChatOffer Worktree() => new()
    {
        Destination = Kind.ManagedWorktree, Title = "Big change", WorkDir = Path.GetFullPath("/work/project-big-change"),
        Branch = "feat/big-change", Commit = Commit, PlanPath = "efforts/big-change/plan.md", SpecPath = "efforts/big-change/spec.md"
    };

    private static Wire.PermissionRequired Request(Wire.ExecuteInNewChatOffer? offer) => new()
    {
        ToolName = "request_autonomous_execution", ToolUseId = "tool", InputRequestId = "prompt", ArgsJson = Args,
        SupportsExactDecision = true, DecisionProof = Proof, NewChatOffer = offer
    };

    [Fact]
    public void DisclosesTheExactDestination()
    {
        var wire = Worktree();
        wire.SourceHasUncommittedChanges = true;
        var tree = NewChatOffer.From(Request(wire), pinned: true)!;
        Assert.Contains(Commit, tree.Destination);
        Assert.Contains("feat/big-change", tree.Destination);
        Assert.Equal(wire.WorkDir, tree.Folder);
        Assert.Contains("uncommitted", tree.Caution);

        wire = Worktree();
        (wire.Destination, wire.Branch, wire.Commit) = (Kind.SharedFolder, "", "");
        var shared = NewChatOffer.From(Request(wire), pinned: true)!;
        Assert.Contains("not in Git", shared.Destination);
        Assert.Contains("shares this chat's folder", shared.Destination);
        Assert.Equal(wire.WorkDir, shared.Folder);
    }

    public static TheoryData<string, Action<Wire.PermissionRequired>> Unsupported => new()
    {
        { "absent", r => r.NewChatOffer = null },
        { "other tool", r => r.ToolName = "request_plan_approval" },
        { "no exact decision", r => r.SupportsExactDecision = false },
        { "background", r => r.BackgroundTurn = true },
        { "unspecified", r => r.NewChatOffer.Destination = Kind.Unspecified },
        { "future kind", r => r.NewChatOffer.Destination = (Kind)99 },
        { "abbreviated commit", r => r.NewChatOffer.Commit = "0123456" },
        { "no branch", r => r.NewChatOffer.Branch = "" },
        { "relative folder", r => r.NewChatOffer.WorkDir = "project" },
        { "disguised folder", r => r.NewChatOffer.WorkDir += "\u202e" },
        { "shared with commit", r => r.NewChatOffer.Destination = Kind.SharedFolder },
        { "no plan", r => r.NewChatOffer.PlanPath = "" },
    };

    [Theory]
    [MemberData(nameof(Unsupported))]
    public void WithholdsAnythingItCannotDisclose(string why, Action<Wire.PermissionRequired> change)
    {
        var request = Request(Worktree());
        Assert.NotNull(NewChatOffer.From(request, pinned: true));
        change(request);
        Assert.True(NewChatOffer.From(request, pinned: true) == null, why);
    }

    [Fact]
    public async Task AcceptsOnceAndFollowsTheChildWithoutLeavingTheParent()
    {
        using var f = new Fixture();
        var (vm, turn) = await f.StartAsync();
        var parent = vm.Selected!;
        var prompt = vm.CurrentPrompt!;
        var accepted = prompt.ExecuteInNewChat();
        Assert.Null(vm.CurrentPrompt);
        Assert.StartsWith("Setting up", vm.CurrentExecution!.Status);
        await prompt.ExecuteInNewChat();
        await prompt.AllowOnce();
        await prompt.Deny();
        f.Reply.SetResult(new() { Ok = true, NewConversationId = "child", Destination = Worktree() });
        await accepted;

        Assert.Equal((parent.Id, "tool", "prompt", Proof, Kind.ManagedWorktree), Assert.Single(f.Accepted));
        Assert.Empty(f.Decisions);
        Assert.Equal(parent.Id, vm.Selected!.Id);
        Assert.Single(vm.Chats, c => c.Id == "child" && c.Title == "Big change");
        Assert.True(vm.CanStop); // the parent's own turn is untouched
        Assert.Equal(("New chat: Big change", "Working", true, false),
            (vm.CurrentExecution!.Heading, vm.CurrentExecution.Status, vm.CurrentExecution.CanOpen, vm.CurrentExecution.CanDismiss));
        Assert.Null(vm.CurrentExecution.Detail);

        await f.Publish(new() { InputRequests = new() { ConversationId = "child", Opened = { new Wire.InputRequest { Id = "p", Kind = "permission" } } } });
        await Until(() => vm.CurrentExecution!.Status == "Waiting for approval" && vm.NeedsInput("child"));
        Assert.True(vm.NeedsInput("child"));
        Assert.False(vm.NeedsInput(parent.Id));
        Assert.Contains("cannot answer", vm.CurrentExecution!.Detail); // malformed: it names no exact decision

        vm.CurrentExecution.Open();
        await vm.HistoryLoaded;
        Assert.Equal("child", vm.Selected!.Id);
        Assert.False(vm.CurrentExecution!.CanOpen);
        await f.Publish(new() { InputRequests = new() { ConversationId = "child", ClosedId = "p" } });
        await Until(() => !vm.NeedsInput("child") && vm.CurrentExecution!.Status == "Working");

        // A first Send into a running reply only warns.
        vm.Draft = "hello";
        await vm.Submit();
        Assert.Equal("hello", vm.Draft);
        Assert.StartsWith("Not sent.", vm.Status);
        Assert.Equal(1, f.Sends);

        await f.Publish(new() { ToolUseStart = new() { ToolUseId = "exit", ToolName = "request_autonomous_exit" } });
        await f.Publish(new() { ToolExecComplete = new() { ToolUseId = "exit" } });
        await f.Publish(new() { FinalResponse = new() });
        await Until(() => vm.CurrentExecution!.Status == "Autonomous run ended");
        vm.CurrentExecution!.Dismiss();
        Assert.Null(vm.CurrentExecution);
        f.End.SetResult();
        await turn;
    }

    [Theory]
    [InlineData(StatusCode.Unimplemented, true, "does not support")]
    [InlineData(StatusCode.FailedPrecondition, true, "no longer available")]
    [InlineData(StatusCode.Unavailable, false, "Could not confirm")]
    [InlineData(StatusCode.DeadlineExceeded, false, "Could not confirm")]
    public async Task FailureIsNeverRetriedOrTurnedIntoApproval(StatusCode code, bool restored, string message)
    {
        using var f = new Fixture();
        var (vm, turn) = await f.StartAsync();
        var prompt = vm.CurrentPrompt!;
        f.Reply.SetException(new RpcException(new(code, "private detail")));
        await prompt.ExecuteInNewChat();
        await prompt.ExecuteInNewChat();
        await prompt.AllowOnce();
        Assert.Single(f.Accepted);
        Assert.Empty(f.Decisions);
        Assert.Equal("Not started", vm.CurrentExecution!.Status);
        Assert.Contains(message, vm.CurrentExecution.Detail);
        Assert.DoesNotContain("private detail", vm.CurrentExecution.Detail);
        Assert.Equal(restored, vm.CurrentPrompt != null);
        if (restored)
        {
            Assert.False(vm.CurrentPrompt!.HasNewChat);
            await vm.CurrentPrompt.Deny();
            Assert.False(Assert.Single(f.Decisions));
        }
        f.End.SetResult();
        await turn;
    }

    [Fact]
    public async Task SetupFailureShowsReasonAndKeptFolder()
    {
        using var f = new Fixture();
        var (vm, turn) = await f.StartAsync();
        f.Reply.SetResult(new() { Error = "the new worktree could not be created.", RetainedPath = "/work/kept" });
        await vm.CurrentPrompt!.ExecuteInNewChat();
        Assert.Equal("the new worktree could not be created. Folder kept: /work/kept", vm.CurrentExecution!.Detail);
        Assert.Null(vm.CurrentPrompt);
        Assert.Single(vm.Chats);
        f.End.SetResult();
        await turn;
    }

    [Fact]
    public async Task ReportsADestinationThatDiffersFromTheApprovedOne()
    {
        using var f = new Fixture();
        var (vm, turn) = await f.StartAsync();
        var other = Worktree();
        other.Commit = new string('f', 40);
        f.Reply.SetResult(new() { Ok = true, NewConversationId = "child", Destination = other });
        await vm.CurrentPrompt!.ExecuteInNewChat();
        Assert.Contains("different destination", vm.CurrentExecution!.Detail);
        f.End.SetResult();
        await turn;
    }

    [Fact]
    public async Task PinnedOwnersAreOfferedANewChatOnlyForTheirOwnChat()
    {
        var request = Request(Worktree());
        Assert.Null(NewChatOffer.From(request, pinned: false)); // even with a full proof
        request.DecisionProof = ByteString.Empty;
        Assert.NotNull(NewChatOffer.From(request, pinned: true));
        foreach (var (pin, offered) in new[] { ("pinned", true), ((string?)null, false) })
        {
            using var f = new Fixture { PinnedConversation = pin };
            var (vm, turn) = await f.StartAsync();
            Assert.Equal(offered, vm.CurrentPrompt!.HasNewChat);
            var accepting = vm.CurrentPrompt.ExecuteInNewChat();
            Assert.Equal(offered ? 1 : 0, f.Accepted.Count);
            Assert.Equal(offered, vm.CurrentPrompt == null); // without an offer the ordinary choices stay
            f.Reply.SetResult(new() { Error = "stopped" });
            await accepting;
            f.End.SetResult();
            await turn;
        }
    }

    [Fact]
    public async Task AnUnpinnedConnectionNeverSendsTheRequest()
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token);
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);
        agent.NewChatReply = new() { Ok = true, NewConversationId = "child" };
        await Assert.ThrowsAsync<InvalidOperationException>(() => ((INewChatSession)session).ExecuteInNewChatAsync("chat", "tool", "prompt",
            Proof, Kind.SharedFolder, timeout.Token));
        Assert.Empty(agent.Calls);
        Assert.Empty(agent.NewChatRequests);
    }

    [Fact]
    public async Task SendsTheExactRequestAndOlderAgentsFailClosed()
    {
        if (OperatingSystem.IsWindows()) return; // pinned sessions need private Unix token files
        using var environment = new AgentSessionTests.CredentialEnvironment("1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var root = Directory.CreateTempSubdirectory("new-chat-").FullName;
        try
        {
            await using var agent = await LoopbackAgent.StartAsync(timeout.Token, true, viewer: new(new()
                { HostInstance = "requester", Contract = "contract", SchemaVersion = 1 }), inputs: new());
            var tokenFile = Path.Combine(root, "token");
            File.WriteAllText(tokenFile, new string('a', 64));
            File.SetUnixFileMode(tokenFile, UnixFileMode.UserRead);
            var selection = Path.Combine(root, "owner.json");
            File.WriteAllText(selection, System.Text.Json.JsonSerializer.Serialize(new
            {
                Identity = new Wire.LifecycleIdentity { Host = "requester", Contract = "contract", Schema = 1, Build = "a", Store = Path.Combine(root, "store") },
                Endpoint = agent.Address, TokenFile = tokenFile, Conversation = "chat", Epoch = "current"
            }));
            using var session = await AgentSession.AttachPinnedAsync(selection, timeout.Token);
            INewChatSession chats = session;
            await Assert.ThrowsAsync<InvalidOperationException>(() => chats.ExecuteInNewChatAsync("other", "tool", "prompt",
                ByteString.Empty, Kind.SharedFolder, timeout.Token));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => chats.ExecuteInNewChatAsync("chat", "tool", "prompt",
                ByteString.Empty, Kind.Unspecified, timeout.Token));
            Assert.DoesNotContain(LoopbackAgent.NewChatPath, agent.Calls);
            // No scripted reply: the fixture answers like an agent without this RPC.
            var error = await Assert.ThrowsAsync<RpcException>(() => chats.ExecuteInNewChatAsync("chat", "tool", "prompt",
                ByteString.Empty, Kind.SharedFolder, timeout.Token));
            Assert.Equal(StatusCode.Unimplemented, error.StatusCode);
            agent.NewChatReply = new() { Ok = true, NewConversationId = "child" };
            Assert.Equal("child", (await chats.ExecuteInNewChatAsync("chat", "tool", "prompt", ByteString.Empty, Kind.SharedFolder, timeout.Token)).NewConversationId);
            Assert.Equal(new Wire.ExecuteInNewChatRequest
            {
                ConversationId = "chat", ToolUseId = "tool", InputRequestId = "prompt", Destination = Kind.SharedFolder
            }, Assert.Single(agent.NewChatRequests));
            Assert.Equal(2, agent.Calls.Count(c => c == LoopbackAgent.NewChatPath));
        }
        finally { Directory.Delete(root, true); }
    }

    private static async Task Until(Func<bool> ready)
    {
        for (var deadline = DateTime.UtcNow.AddSeconds(5); !ready(); await Task.Delay(5))
            Assert.True(DateTime.UtcNow < deadline, "Timed out");
    }

    private sealed class Fixture : IAgentSession, ITurnSession, IPromptSession, INewChatSession
    {
        private Channel<Wire.StreamProcessResponse> child = Channel.CreateUnbounded<Wire.StreamProcessResponse>();
        public string? PinnedConversation { get; init; } = "pinned";
        public int Sends { get; private set; }
        public TaskCompletionSource End { get; } = new();
        public TaskCompletionSource<Wire.ExecuteInNewChatResponse> Reply { get; } = new();
        public List<(string, string, string, ByteString, Kind)> Accepted { get; } = [];
        public List<bool> Decisions { get; } = [];

        public ValueTask Publish(Wire.StreamProcessResponse message) => child.Writer.WriteAsync(message);

        public async Task<(WorkspaceViewModel, Task)> StartAsync()
        {
            var vm = new WorkspaceViewModel { AdoptChat = _ => { } };
            await vm.LoadAsync(this, "fixture", default);
            await vm.HistoryLoaded;
            vm.Draft = "go";
            var turn = vm.Send();
            Assert.NotNull(vm.CurrentPrompt);
            return (vm, turn);
        }

        public async IAsyncEnumerable<Wire.StreamProcessResponse> SendAsync(string id, string text,
            [EnumeratorCancellation] CancellationToken token)
        {
            Sends++;
            yield return new() { PermissionRequired = Request(Worktree()) };
            await End.Task.WaitAsync(token);
            yield return new() { FinalResponse = new() };
        }

        public Task<bool> DecideAsync(string chat, string tool, string prompt, bool allow, ByteString proof, CancellationToken token)
        {
            Decisions.Add(allow);
            return Task.FromResult(true);
        }

        public Task<Wire.ExecuteInNewChatResponse> ExecuteInNewChatAsync(string chat, string tool, string prompt,
            ByteString proof, Kind destination, CancellationToken token)
        {
            Accepted.Add((chat, tool, prompt, proof, destination));
            return Reply.Task;
        }

        // As with a real agent, each connection owns one chat.
        public Task<IAgentSession> OpenStartedChatAsync(string chat, CancellationToken token) =>
            Task.FromResult<IAgentSession>(new Fixture { PinnedConversation = chat, child = child });

        public IAsyncEnumerable<Wire.StreamProcessResponse> WatchChatAsync(string chat, Wire.StreamProcessResponse? after,
            CancellationToken token) => child.Reader.ReadAllAsync(token);

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ChatSummary>>([]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => AsyncEnumerable.Empty<HistoryPage>();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() => child.Writer.TryComplete();
    }
}
