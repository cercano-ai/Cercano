using Grpc.Core;
using Wire = global::Agent;
using Xunit;

namespace Cercano.Desktop.Tests;

/// <summary>
/// Phase 5 item 1: the Organize projects invitation is offered once per agent after a successful
/// history discovery, counts only pre-existing unfiled chats, and never starts anything by itself.
/// Synthetic store and chats, isolated HOME and a temporary navigation file per test.
/// </summary>
[Collection("Credential environment")]
public sealed class OrganizerInvitationTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private static readonly ChatSummary[] Chats =
    [
        new("mine", "Mine", "/work/repo-a", "", Now),
        new("a2", "Second", "/work/repo-a", "", Now.AddMinutes(-1)),
        new("loose", "Loose", "/work/repo-b", "", Now.AddMinutes(-2)),
        new("old", "Archived loose", "/work/repo-b", "", Now.AddMinutes(-3), Archived: true),
    ];

    private readonly IsolatedHome home = new();
    private string StorePath => Path.Combine(home.Folder.FullName, "nav", "chat-navigation.json");
    private string InvitationPath => Path.Combine(home.Folder.FullName, "nav", OrganizerInvitationStore.FileName);

    public void Dispose() => home.Dispose();

    private async Task<WorkspaceViewModel> Start(IAgentSession session, string identity = "agent")
    {
        var vm = new WorkspaceViewModel { LateTitleDelays = [] };
        await vm.ConfigureNavigationAsync(identity, new ChatNavigation(StorePath));
        await vm.LoadAsync(session, "fixture", default);
        await vm.HistoryLoaded;
        await vm.RefreshProjectsAsync();
        return vm;
    }

    private static (FakeProjectStore Store, string Alpha) Filed()
    {
        var store = new FakeProjectStore();
        var alpha = store.AddProject("Alpha");
        store.ExternalMove("mine", alpha);
        return (store, alpha);
    }

    private static ProjectWorkspaceSession Session(FakeProjectStore store, IReadOnlyList<ChatSummary>? chats = null, bool older = false) =>
        new(store) { Chats = chats ?? Chats, Older = older, PinnedConversation = null };

    [Fact]
    public async Task OfferedAfterDiscoveryWithCountsAndNothingStarts()
    {
        var (store, _) = Filed();
        using var session = Session(store);
        var vm = await Start(session);
        Assert.True(vm.ShowOrganizerInvitation);
        Assert.Equal(new OrganizerCounts(2, 1), vm.OrganizerCounts);
        Assert.Contains("2 earlier chats are not in a project", vm.OrganizerInvitationText);
        Assert.Contains("Nothing is analyzed until you start", vm.OrganizerInvitationText);
        Assert.Contains("1 archived chat is left out", vm.OrganizerInvitationText);
        Assert.True(vm.CanOpenProjectOrganizer);
        Assert.Equal(0, store.Applies); // showing the invitation changes nothing
        Assert.Empty(session.Sent);     // and sends nothing to a model
        Assert.False(File.Exists(InvitationPath)); // unanswered until the user chooses
    }

    [Fact]
    public async Task NotNowPersistsPerAgentAndIsNotRepeated()
    {
        var (store, _) = Filed();
        using (var session = Session(store))
        {
            var vm = await Start(session);
            Assert.True(vm.ShowOrganizerInvitation);
            vm.AnswerOrganizerInvitation();
            Assert.False(vm.ShowOrganizerInvitation);
            Assert.True(vm.CanOpenProjectOrganizer); // the entry points remain
            // A later sidebar refresh or reload in the same window does not bring it back.
            await vm.LoadAsync(session, "fixture", default);
            await vm.RefreshProjectsAsync();
            Assert.False(vm.ShowOrganizerInvitation);
        }
        Assert.True(File.Exists(InvitationPath));
        Assert.DoesNotContain("agent", File.ReadAllText(InvitationPath)); // only the hashed scope is stored

        // A new window for the same agent: not shown again.
        using (var session = Session(store))
            Assert.False((await Start(session)).ShowOrganizerInvitation);

        // Another agent has its own answer.
        using (var session = Session(store))
            Assert.True((await Start(session, "other-agent")).ShowOrganizerInvitation);
    }

    [Fact]
    public async Task NewTerminalChatsAfterDiscoveryAreNotCountedOrReinvited()
    {
        var (store, alpha) = Filed();
        store.ExternalMove("a2", alpha);
        store.ExternalMove("loose", alpha);
        store.ExternalMove("old", alpha);
        using (var session = Session(store))
        {
            // Everything filed at first discovery: nothing to invite for; recorded as answered.
            var vm = await Start(session);
            Assert.False(vm.ShowOrganizerInvitation);
            Assert.Equal(new OrganizerCounts(0, 0), vm.OrganizerCounts);
        }
        Assert.True(File.Exists(InvitationPath));
        // Later terminal chats appear Unfiled: the entry points cover them; no invitation.
        using (var session = Session(store, [.. Chats, new("term", "From the terminal", "/work/repo-c", "", Now)]))
        {
            var vm = await Start(session);
            Assert.False(vm.ShowOrganizerInvitation);
            Assert.True(vm.CanOpenProjectOrganizer);
            Assert.Contains(vm.Sidebar, r => r.UnfiledGroup);
        }
    }

    [Fact]
    public async Task OfferedChatsFiledElsewhereRetireTheInvitation()
    {
        var (store, alpha) = Filed();
        using var session = Session(store);
        var vm = await Start(session);
        Assert.True(vm.ShowOrganizerInvitation);
        store.ExternalMove("a2", alpha);
        await vm.RefreshProjectsAsync();
        Assert.Equal(new OrganizerCounts(1, 1), vm.OrganizerCounts);
        Assert.Contains("1 earlier chat is not in a project", vm.OrganizerInvitationText);
        store.ExternalMove("loose", alpha);
        await vm.RefreshProjectsAsync();
        Assert.False(vm.ShowOrganizerInvitation);
    }

    [Fact]
    public async Task OlderAgentAndFailedDiscoveryNeverInvite()
    {
        using (var older = Session(new(), older: true))
        {
            var vm = await Start(older);
            Assert.False(vm.ShowOrganizerInvitation);
            Assert.False(vm.CanOpenProjectOrganizer);
        }
        var (store, _) = Filed();
        using var failing = new CountingSession(Session(store)) { FailList = true };
        var model = new WorkspaceViewModel { LateTitleDelays = [] };
        await model.ConfigureNavigationAsync("agent", new ChatNavigation(StorePath));
        await Assert.ThrowsAsync<RpcException>(() => model.LoadAsync(failing, "fixture", default));
        Assert.False(model.ShowOrganizerInvitation);
        Assert.False(File.Exists(InvitationPath));
    }

    [Fact]
    public async Task AgentCountsArePreferredWhenAvailable()
    {
        var (store, _) = Filed();
        using var session = new CountingSession(Session(store)) { Counts = new(250, 12) };
        var vm = await Start(session);
        await WaitAsync(() => vm.ShowOrganizerInvitation);
        Assert.Equal(new OrganizerCounts(250, 12), vm.OrganizerCounts);
        Assert.Contains("250 earlier chats", vm.OrganizerInvitationText);
        Assert.Contains("12 archived chats are left out", vm.OrganizerInvitationText);
    }

    [Fact]
    public async Task UnimplementedAgentCountsFallBackToTheDiscoveredList()
    {
        var (store, _) = Filed();
        using var session = new CountingSession(Session(store)) { CountsUnimplemented = true };
        var vm = await Start(session);
        await WaitAsync(() => vm.ShowOrganizerInvitation);
        Assert.Equal(new OrganizerCounts(2, 1), vm.OrganizerCounts);
    }

    [Fact]
    public async Task UnwritableStoreStillAnswersForThisWindow()
    {
        var (store, _) = Filed();
        using var session = Session(store);
        var vm = await Start(session);
        Directory.CreateDirectory(InvitationPath); // a directory where the file belongs: writes fail
        vm.OrganizerInvitations = new OrganizerInvitationStore(InvitationPath);
        Assert.True(vm.ShowOrganizerInvitation);
        vm.AnswerOrganizerInvitation();
        Assert.False(vm.ShowOrganizerInvitation);
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.True(condition());
    }

    // Adds the optional count contract (or a failing list) to the shared synthetic session.
    private sealed class CountingSession(ProjectWorkspaceSession inner) : IAgentSession, IProjectSession, IOrganizerCountSession
    {
        public OrganizerCounts? Counts { get; init; }
        public bool CountsUnimplemented { get; init; }
        public bool FailList { get; init; }

        public async Task<OrganizerCounts> GetOrganizerCountsAsync(CancellationToken token)
        {
            await Task.Yield();
            if (CountsUnimplemented || Counts == null) throw new RpcException(new(StatusCode.Unimplemented, ""));
            return Counts;
        }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            FailList ? throw new RpcException(new(StatusCode.Unavailable, "down")) : inner.ListAsync(token);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => inner.ReadHistoryAsync(id, token);
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => inner.SetCloudProfileKeyAsync(name, key, token);
        public Task<Wire.ProjectSnapshot> GetProjectSnapshotAsync(CancellationToken token) => inner.GetProjectSnapshotAsync(token);
        public Task<Wire.ProjectMutationResponse> MutateProjectsAsync(Wire.ProjectMutationRequest request, CancellationToken token) =>
            inner.MutateProjectsAsync(request, token);
        public Task<Wire.ProjectMutationResponse> UndoProjectActionAsync(Wire.UndoProjectActionRequest request, CancellationToken token) =>
            inner.UndoProjectActionAsync(request, token);
        public Task<Wire.CreateProjectChatResponse> CreateProjectChatAsync(Wire.CreateProjectChatRequest request, CancellationToken token) =>
            inner.CreateProjectChatAsync(request, token);
        public void Dispose() => inner.Dispose();
    }
}
