using Grpc.Core;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

// Phase 2 desktop contract: synthetic project store only, HOME isolated per test.
[Collection("Credential environment")]
public sealed class ProjectSessionTests
{
    private static readonly ChatSummary Mine = new("mine", "Mine", "/work/mine", "Recap", DateTimeOffset.UnixEpoch);
    private static readonly ChatSummary Other = new("other", "Other", "/work/other", "", DateTimeOffset.UnixEpoch);

    private static async Task<WorkspaceViewModel> Load(IAgentSession session)
    {
        var vm = new WorkspaceViewModel { LateTitleDelays = [] };
        await vm.LoadAsync(session, "fixture", default);
        await vm.HistoryLoaded;
        await vm.RefreshProjectsAsync();
        return vm;
    }

    private static ProjectWorkspaceSession Session(FakeProjectStore store, bool older = false) =>
        new(store) { Older = older, Chats = [Mine, Other] };

    // ---- snapshot / refresh ----

    [Fact]
    public async Task EmptyStoreIsSupportedAndEmpty()
    {
        using var home = new IsolatedHome();
        using var session = Session(new());
        var vm = await Load(session);
        Assert.Equal(ProjectSupport.Supported, vm.ProjectSupport);
        Assert.Empty(vm.Projects.Projects);
        Assert.Empty(vm.Projects.Membership);
        Assert.Null(vm.ProjectUndoLabel);
        Assert.Equal(2, vm.Chats.Count()); // chats unaffected, all Unfiled
    }

    [Fact]
    public async Task EmptyProjectsAreListedIndependentlyOfChatHistory()
    {
        using var home = new IsolatedHome();
        var store = new FakeProjectStore();
        var empty = store.AddProject("Empty", "/work/empty");
        using var session = Session(store);
        session.Chats = []; // no chats at all, e.g. a paged or empty history
        var vm = await Load(session);
        var project = Assert.Single(vm.Projects.Projects);
        Assert.Equal(new ProjectInfo(empty, "Empty", "/work/empty", 0), project);
    }

    [Fact]
    public async Task RefreshPicksUpAnotherClientsFilingAndCounts()
    {
        using var home = new IsolatedHome();
        var store = new FakeProjectStore();
        var p = store.AddProject("Alpha");
        using var session = Session(store);
        var vm = await Load(session);
        Assert.Null(vm.Projects.ProjectOf("other"));
        store.ExternalMove("other", p);
        Assert.True(await vm.RefreshProjectsAsync());
        Assert.Equal(p, vm.Projects.ProjectOf("other"));
        Assert.Equal(1, Assert.Single(vm.Projects.Projects).MemberCount);
        // Sidebar metadata refresh also re-reads projects.
        store.ExternalMove("other", null);
        await vm.RefreshMetadataAsync();
        Assert.Null(vm.Projects.ProjectOf("other"));
        Assert.Equal(0, vm.Projects.Projects[0].MemberCount);
        Assert.Equal("/work/other", vm.Chats.Single(c => c.Id == "other").Project); // directory field intact
    }

    [Fact]
    public async Task InconsistentOrOlderSnapshotsAreIgnored()
    {
        Assert.Null(ProjectState.FromWire(new Wire.ProjectSnapshot
        {
            Revision = 1, Memberships = { new Wire.ProjectMembership { ConversationId = "c", ProjectId = "missing" } }
        }));
        Assert.Null(ProjectState.FromWire(new Wire.ProjectSnapshot
        {
            Revision = 1, Projects = { new Wire.ProjectSummary { Id = "a" }, new Wire.ProjectSummary { Id = "a" } }
        }));
        Assert.Null(ProjectState.FromWire(new Wire.ProjectSnapshot
        {
            Revision = 1, Projects = { new Wire.ProjectSummary { Id = "a" }, new Wire.ProjectSummary { Id = "b" } },
            Memberships = { new Wire.ProjectMembership { ConversationId = "c", ProjectId = "a" }, new Wire.ProjectMembership { ConversationId = "c", ProjectId = "b" } }
        }));

        using var home = new IsolatedHome();
        var store = new FakeProjectStore();
        store.AddProject("A");
        using var session = Session(store);
        var vm = await Load(session);
        var before = vm.Projects;
        session.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var refresh = vm.RefreshProjectsAsync();
        Assert.Same(refresh, vm.RefreshProjectsAsync()); // coalesced
        session.Hold.SetResult();
        await refresh;
        Assert.Equal(before.Revision, vm.Projects.Revision);
    }

    // ---- unsupported fallback ----

    [Fact]
    public async Task OlderAgentFallsBackToFoldersWithoutClaimingSaves()
    {
        using var home = new IsolatedHome();
        using var session = Session(new(), older: true);
        var vm = await Load(session);
        Assert.Equal(ProjectSupport.Unsupported, vm.ProjectSupport);
        var chatsBefore = vm.Chats.ToArray();
        Assert.Equal(ProjectOutcome.Unsupported, await vm.ChangeProjectsAsync(ProjectChange.Create("New")));
        Assert.Equal(WorkspaceViewModel.ProjectsUnsupported, vm.Status);
        Assert.Contains("nothing was saved", vm.Status);
        Assert.Equal(ProjectOutcome.Unsupported, (await vm.CreateProjectChatAsync("p1")).Outcome);
        Assert.Equal(ProjectOutcome.Unsupported, await vm.UndoProjectAsync());
        Assert.False(vm.HasPendingProjectRetry);
        Assert.Equal(chatsBefore, vm.Chats.ToArray());
        Assert.Contains(vm.Sidebar, e => e.ProjectHeader); // folder grouping remains
    }

    [Fact]
    public async Task SessionWithoutAdapterIsUnsupported()
    {
        using var home = new IsolatedHome();
        using var session = new PlainSession();
        var vm = new WorkspaceViewModel { LateTitleDelays = [] };
        await vm.LoadAsync(session, "fixture", default);
        Assert.Equal(ProjectSupport.Unsupported, vm.ProjectSupport);
        Assert.Equal(ProjectOutcome.Unsupported, await vm.ChangeProjectsAsync(ProjectChange.Create("X")));
    }

    [Fact]
    public async Task UnimplementedOverRealTransportFallsBack()
    {
        using var home = new IsolatedHome();
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var agent = await ProjectFakeAgent.StartAsync(older: true, timeout.Token);
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);
        var error = await Assert.ThrowsAsync<RpcException>(() => session.GetProjectSnapshotAsync(timeout.Token));
        Assert.Equal(StatusCode.Unimplemented, error.StatusCode);
    }

    // ---- wire adapter ----

    [Fact]
    public async Task AdapterRoundTripsOverLoopbackWithReplay()
    {
        using var home = new IsolatedHome();
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var agent = await ProjectFakeAgent.StartAsync(older: false, timeout.Token);
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);
        var snapshot = await session.GetProjectSnapshotAsync(timeout.Token);
        Assert.Empty(snapshot.Projects);

        var create = new Wire.ProjectMutationRequest
        {
            ActionId = "a1", ExpectedRevision = snapshot.Revision, Create = new() { Name = "Alpha", DefaultDir = "/work/a" }
        };
        agent.DropNextAnswers = 1;
        await Assert.ThrowsAsync<RpcException>(() => session.MutateProjectsAsync(create, timeout.Token));
        var replay = await session.MutateProjectsAsync(create, timeout.Token);
        Assert.True(replay.Result.Replayed);
        Assert.Equal(["a1"], agent.Store.AppliedActions);
        Assert.Single(replay.Snapshot.Projects);

        var stale = create.Clone();
        stale.ActionId = "a2";
        var aborted = await Assert.ThrowsAsync<RpcException>(() => session.MutateProjectsAsync(stale, timeout.Token));
        Assert.Equal(StatusCode.Aborted, aborted.StatusCode);

        var chat = await session.CreateProjectChatAsync(new()
        {
            ActionId = "a3", ExpectedRevision = replay.Snapshot.Revision, ProjectId = replay.Result.ProjectId, ConversationId = "c1"
        }, timeout.Token);
        Assert.Equal(("c1", "/work/a"), (chat.ConversationId, chat.WorkDir));

        var undo = await session.UndoProjectActionAsync(new() { ActionId = "u1", TargetActionId = "a3" }, timeout.Token);
        Assert.Equal("a3", undo.Result.UndoneActionId);
        Assert.Equal(["/agent.Agent/GetProjectSnapshot", "/agent.Agent/MutateProjects", "/agent.Agent/MutateProjects",
            "/agent.Agent/MutateProjects", "/agent.Agent/CreateProjectChat", "/agent.Agent/UndoProjectAction"],
            agent.Calls.Select(c => c.Path));
    }

    // ---- mutations, retry identity, stale ----

    [Fact]
    public async Task LostResponseRetriesWithTheSameActionIdentity()
    {
        using var home = new IsolatedHome();
        var store = new FakeProjectStore();
        var p = store.AddProject("Alpha");
        using var session = Session(store);
        var vm = await Load(session);
        var ids = new Queue<string>(["first", "second"]);
        vm.NewProjectActionId = ids.Dequeue;

        // Lost answer and no confirming snapshot: the history step is ours, so it confirms.
        session.DropNextAnswers = 1;
        Assert.Equal(ProjectOutcome.Applied, await vm.ChangeProjectsAsync(ProjectChange.Move("other", p)));
        Assert.Equal(["first"], store.AppliedActions);
        Assert.False(vm.HasPendingProjectRetry);
        Assert.Equal(p, vm.Projects.ProjectOf("other"));

        // Lost answer while the refresh also fails: stays pending, retry is a replay.
        session.DropNextAnswers = 1;
        var failingRefresh = new FailingSnapshots(session);
        var vm2 = await Load(failingRefresh);
        vm2.NewProjectActionId = () => "retry-me";
        failingRefresh.FailSnapshots = true;
        Assert.Equal(ProjectOutcome.Unconfirmed, await vm2.ChangeProjectsAsync(ProjectChange.Move("mine", p)));
        Assert.True(vm2.HasPendingProjectRetry);
        Assert.Equal(WorkspaceViewModel.ProjectsUnconfirmed, vm2.Status);
        vm2.NewProjectActionId = () => throw new InvalidOperationException("must reuse the pending identity");
        failingRefresh.FailSnapshots = false;
        Assert.Equal(ProjectOutcome.Applied, await vm2.ChangeProjectsAsync(ProjectChange.Move("mine", p)));
        Assert.Equal(1, store.AppliedActions.Count(a => a == "retry-me"));
        var sent = failingRefresh.Mutations;
        Assert.Equal(2, sent.Count);
        Assert.Equal(sent[0], sent[1]); // same action id and expected revision
        Assert.False(vm2.HasPendingProjectRetry);
    }

    [Fact]
    public async Task DifferentChangeAfterLossGetsANewIdentity()
    {
        using var home = new IsolatedHome();
        var store = new FakeProjectStore();
        var p = store.AddProject("Alpha");
        using var inner = Session(store);
        var session = new FailingSnapshots(inner);
        var vm = await Load(session);
        var n = 0;
        vm.NewProjectActionId = () => "id" + ++n;
        inner.DropNextAnswers = 1;
        session.FailSnapshots = true;
        Assert.Equal(ProjectOutcome.Unconfirmed, await vm.ChangeProjectsAsync(ProjectChange.Move("mine", p)));
        session.FailSnapshots = false;
        await vm.RefreshProjectsAsync();
        Assert.Equal(ProjectOutcome.Applied, await vm.ChangeProjectsAsync(ProjectChange.Create("Beta")));
        Assert.Equal(["id1", "id2"], session.Mutations.Select(m => m.ActionId));
    }

    [Fact]
    public async Task StaleRevisionRefreshesAndSavesNothing()
    {
        using var home = new IsolatedHome();
        var store = new FakeProjectStore();
        var p = store.AddProject("Alpha");
        using var session = Session(store);
        var vm = await Load(session);
        store.ExternalMove("other", p); // another client, unseen
        Assert.Equal(ProjectOutcome.Stale, await vm.ChangeProjectsAsync(ProjectChange.Rename(p, "Renamed")));
        Assert.Equal(WorkspaceViewModel.ProjectsStale, vm.Status);
        Assert.Empty(store.AppliedActions);
        Assert.Equal(store.Revision, vm.Projects.Revision);
        Assert.Equal(p, vm.Projects.ProjectOf("other"));
        Assert.False(vm.HasPendingProjectRetry);
        Assert.Equal(ProjectOutcome.Applied, await vm.ChangeProjectsAsync(ProjectChange.Rename(p, "Renamed")));
        Assert.Equal("Renamed", vm.Projects.Projects.Single().Name);
    }

    [Fact]
    public async Task RejectionsAreGenericAndNotRetried()
    {
        using var home = new IsolatedHome();
        using var session = Session(new());
        var vm = await Load(session);
        Assert.Equal(ProjectOutcome.Rejected, await vm.ChangeProjectsAsync(ProjectChange.Rename("missing", "X")));
        Assert.Equal(WorkspaceViewModel.ProjectsRejected, vm.Status);
        Assert.DoesNotContain("no such project", vm.Status);
        Assert.False(vm.HasPendingProjectRetry);
        Assert.Equal(ProjectOutcome.Unavailable, await vm.ChangeProjectsAsync(ProjectChange.Create("  ")));
        Assert.Equal(ProjectOutcome.Unavailable, await vm.ChangeProjectsAsync(ProjectChange.Create("Rel", "relative/dir")));
    }

    [Fact]
    public async Task ConcurrentChangeIsRefused()
    {
        using var home = new IsolatedHome();
        using var session = Session(new());
        var vm = await Load(session);
        session.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = vm.ChangeProjectsAsync(ProjectChange.Create("A"));
        Assert.True(vm.ChangingProjects);
        Assert.Equal(ProjectOutcome.Unavailable, await vm.ChangeProjectsAsync(ProjectChange.Create("B")));
        Assert.Equal(WorkspaceViewModel.ProjectsBusy, vm.Status);
        session.Hold.SetResult();
        Assert.Equal(ProjectOutcome.Applied, await first);
        Assert.False(vm.ChangingProjects);
    }

    [Fact]
    public async Task ReloadSupersedesAnInFlightChange()
    {
        using var home = new IsolatedHome();
        var store = new FakeProjectStore();
        using var session = Session(store);
        var vm = await Load(session);
        session.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var change = vm.ChangeProjectsAsync(ProjectChange.Create("A"));
        using var replacement = Session(store);
        await vm.LoadAsync(replacement, "fixture", default);
        session.Hold.SetResult();
        Assert.Equal(ProjectOutcome.Superseded, await change);
        Assert.False(vm.HasPendingProjectRetry);
    }

    [Fact]
    public async Task HandoverDuringTheFirstSnapshotReadsProjectsAgain()
    {
        // After a desktop update the previous chat is resumed at once, possibly before the first answer.
        using var home = new IsolatedHome();
        var store = new FakeProjectStore();
        store.AddProject("Alpha");
        using var first = Session(store);
        first.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resumed = new ProjectWorkspaceSession(store) { PinnedConversation = "other", Chats = [Mine, Other] };
        var vm = new WorkspaceViewModel { LateTitleDelays = [], AdoptChat = _ => { } };
        vm.ResumeOwner = (_, _) => Task.FromResult<IAgentSession>(resumed);
        await vm.LoadAsync(first, "fixture", default);
        await vm.HistoryLoaded;
        Assert.Equal(ProjectSupport.Unknown, vm.ProjectSupport);

        await vm.RestoreUpdatedChatAsync("other");
        Assert.Equal("other", vm.Selected?.Id);
        first.Hold.SetResult(); // the replaced session's answer is still ignored
        for (var i = 0; i < 100 && vm.ProjectSupport == ProjectSupport.Unknown; i++) await Task.Delay(20);
        Assert.Equal(ProjectSupport.Supported, vm.ProjectSupport);
        Assert.Equal("Alpha", Assert.Single(vm.Projects.Projects).Name);
    }

    // ---- labeled Undo ----

    [Fact]
    public async Task UndoFollowsOneChronologicalHistoryWithLabels()
    {
        using var home = new IsolatedHome();
        var store = new FakeProjectStore();
        var p = store.AddProject("Alpha");
        using var session = Session(store);
        var vm = await Load(session);
        Assert.Null(vm.ProjectUndoLabel);
        Assert.Equal(ProjectOutcome.Unavailable, await vm.UndoProjectAsync());
        Assert.Equal(WorkspaceViewModel.ProjectUndoNothing, vm.Status);

        await vm.ChangeProjectsAsync(ProjectChange.Move("mine", p));
        await vm.ChangeProjectsAsync(ProjectChange.Rename(p, "Beta"));
        Assert.Equal("Undo rename “Alpha”", vm.ProjectUndoLabel);
        Assert.Equal(ProjectOutcome.Applied, await vm.UndoProjectAsync());
        Assert.Equal("Alpha", vm.Projects.Projects.Single().Name);
        Assert.Equal(p, vm.Projects.ProjectOf("mine"));
        Assert.Equal("Undo move chat", vm.ProjectUndoLabel);
        Assert.Equal(ProjectOutcome.Applied, await vm.UndoProjectAsync());
        Assert.Null(vm.Projects.ProjectOf("mine"));
    }

    [Fact]
    public async Task RefusedUndoKeepsTheActionAndExplains()
    {
        using var home = new IsolatedHome();
        var store = new FakeProjectStore();
        var p = store.AddProject("Alpha");
        using var session = Session(store);
        var vm = await Load(session);
        await vm.ChangeProjectsAsync(ProjectChange.Move("mine", p));
        store.RefuseUndo = ["Chat was moved by another client."];
        Assert.Equal(ProjectOutcome.Conflict, await vm.UndoProjectAsync());
        Assert.Equal(WorkspaceViewModel.ProjectUndoConflict, vm.Status);
        Assert.Equal(["Chat was moved by another client."], vm.ProjectUndoConflicts);
        Assert.Equal("Undo move chat", vm.ProjectUndoLabel);
        Assert.Equal(p, vm.Projects.ProjectOf("mine"));
    }

    [Fact]
    public async Task LostUndoAnswerRetriesTheSameUndo()
    {
        using var home = new IsolatedHome();
        var store = new FakeProjectStore();
        var p = store.AddProject("Alpha");
        using var inner = Session(store);
        var session = new FailingSnapshots(inner);
        var vm = await Load(session);
        await vm.ChangeProjectsAsync(ProjectChange.Move("mine", p));
        inner.DropNextAnswers = 1;
        session.FailSnapshots = true;
        Assert.Equal(ProjectOutcome.Unconfirmed, await vm.UndoProjectAsync());
        Assert.True(vm.HasPendingProjectRetry);
        session.FailSnapshots = false;
        Assert.Equal(ProjectOutcome.Applied, await vm.UndoProjectAsync());
        Assert.Equal(2, session.Undos.Count);
        Assert.Equal(session.Undos[0], session.Undos[1]);
        Assert.Null(vm.Projects.ProjectOf("mine"));
        Assert.Equal(1, store.AppliedActions.Count(a => a == session.Undos[0].ActionId));
    }

    // ---- new chat destination ----

    [Fact]
    public async Task NewChatInProjectUsesDefaultOrOverrideDirectory()
    {
        using var home = new IsolatedHome();
        var store = new FakeProjectStore();
        var p = store.AddProject("Alpha", "/work/alpha");
        using var session = Session(store);
        var vm = await Load(session);
        vm.NewConversationId = () => "c-default";
        var made = await vm.CreateProjectChatAsync(p);
        Assert.Equal(new ProjectChatResult(ProjectOutcome.Applied, "c-default", "/work/alpha"), made);
        Assert.Equal(p, vm.Projects.ProjectOf("c-default"));
        Assert.Equal("/work/alpha", vm.Chats.Single(c => c.Id == "c-default").Project);

        vm.NewConversationId = () => "c-override";
        made = await vm.CreateProjectChatAsync(p, "/work/elsewhere");
        Assert.Equal("/work/elsewhere", made.WorkDir);
        Assert.Equal("/work/elsewhere", store.ChatDirs["c-override"]);
        Assert.Equal("Mine", vm.Selected!.Title); // selection/ownership left to the caller
        Assert.Equal("/work/mine", vm.Chats.Single(c => c.Id == "mine").Project);

        Assert.Equal(ProjectOutcome.Unavailable, (await vm.CreateProjectChatAsync(p, "relative")).Outcome);
        Assert.Equal(ProjectOutcome.Unavailable, (await vm.CreateProjectChatAsync("unknown")).Outcome);
    }

    [Fact]
    public async Task NewChatRetryReusesConversationAndAction()
    {
        using var home = new IsolatedHome();
        var store = new FakeProjectStore();
        var p = store.AddProject("Alpha", "/work/alpha");
        using var inner = Session(store);
        var session = new FailingSnapshots(inner);
        var vm = await Load(session);
        var ids = 0;
        vm.NewConversationId = () => "chat" + ++ids;
        inner.DropNextAnswers = 1;
        Assert.Equal(ProjectOutcome.Unconfirmed, (await vm.CreateProjectChatAsync(p)).Outcome);
        Assert.True(vm.HasPendingProjectRetry); // the snapshot shows it, but only the replay carries its directory
        var made = await vm.CreateProjectChatAsync(p);
        Assert.Equal(new ProjectChatResult(ProjectOutcome.Applied, "chat1", "/work/alpha"), made);
        Assert.Equal(1, ids);
        Assert.Equal(session.Chats[0], session.Chats[1]);
        Assert.Single(store.ChatDirs);
    }

    // ---- filing leaves running work alone ----

    [Fact]
    public async Task FilingPreservesStreamsDraftsQueuesPathsAndSelection()
    {
        using var home = new IsolatedHome();
        var store = new FakeProjectStore();
        var p = store.AddProject("Alpha", "/work/alpha");
        using var session = Session(store);
        var vm = await Load(session);
        Assert.Equal("mine", vm.Selected!.Id);
        vm.Draft = "first";
        var turn = vm.Submit();
        await session.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(vm.CanStop);
        vm.Draft = "queued";
        await vm.Submit();
        Assert.Equal(["queued"], vm.QueuedPrompts);
        vm.Draft = "unsent draft";
        var transcript = vm.Transcript;
        var chats = vm.Chats.ToArray();

        Assert.Equal(ProjectOutcome.Applied, await vm.ChangeProjectsAsync(ProjectChange.Move("mine", p)));
        Assert.Equal(ProjectOutcome.Applied, await vm.ChangeProjectsAsync(ProjectChange.Rename(p, "Beta")));
        Assert.Equal(ProjectOutcome.Applied, await vm.ChangeProjectsAsync(ProjectChange.Delete(p)));
        Assert.Equal(ProjectOutcome.Applied, await vm.UndoProjectAsync());
        await vm.RefreshMetadataAsync();

        Assert.Equal(p, vm.Projects.ProjectOf("mine"));
        Assert.True(vm.CanStop);                       // stream still running
        Assert.Equal("unsent draft", vm.Draft);        // draft intact
        Assert.Equal(["queued"], vm.QueuedPrompts);    // queue intact
        Assert.Same(transcript, vm.Transcript);        // transcript not reloaded
        Assert.Equal("mine", vm.Selected!.Id);         // selection and ownership intact
        Assert.Equal(chats, vm.Chats.ToArray());       // directories (Project field) untouched
        Assert.Equal(["first"], session.Sent);

        session.FinishTurn();
        await turn;
        for (var i = 0; i < 200 && session.Sent.Count < 2; i++) await Task.Delay(10);
        Assert.Equal(["first", "queued"], session.Sent);
    }

    [Fact]
    public async Task IsolatedHomeIsUsed()
    {
        var original = Environment.GetEnvironmentVariable("HOME");
        using (var home = new IsolatedHome())
        {
            Assert.Equal(home.Folder.FullName, Environment.GetEnvironmentVariable("HOME"));
            Assert.Equal(home.Folder.FullName, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            using var session = Session(new());
            await Load(session);
            Assert.DoesNotContain(home.Folder.EnumerateFileSystemInfos("*", SearchOption.AllDirectories),
                f => f.Name.Contains("project", StringComparison.OrdinalIgnoreCase)); // nothing persisted locally
        }
        Assert.Equal(original, Environment.GetEnvironmentVariable("HOME"));
    }

    /// <summary>Wraps a session; can fail snapshot reads and records each project request sent.</summary>
    private sealed class FailingSnapshots(ProjectWorkspaceSession inner) : IAgentSession, IWorkspaceTurnSession, IProjectSession
    {
        internal bool FailSnapshots { get; set; }
        internal List<Wire.ProjectMutationRequest> Mutations { get; } = [];
        internal List<Wire.UndoProjectActionRequest> Undos { get; } = [];
        internal List<Wire.CreateProjectChatRequest> Chats { get; } = [];
        public string? PinnedConversation => inner.PinnedConversation;

        public Task<Wire.ProjectSnapshot> GetProjectSnapshotAsync(CancellationToken token) => FailSnapshots
            ? Task.FromException<Wire.ProjectSnapshot>(new RpcException(new(StatusCode.Unavailable, "")))
            : inner.GetProjectSnapshotAsync(token);
        public Task<Wire.ProjectMutationResponse> MutateProjectsAsync(Wire.ProjectMutationRequest request, CancellationToken token)
        {
            Mutations.Add(request.Clone());
            return inner.MutateProjectsAsync(request, token);
        }
        public Task<Wire.ProjectMutationResponse> UndoProjectActionAsync(Wire.UndoProjectActionRequest request, CancellationToken token)
        {
            Undos.Add(request.Clone());
            return inner.UndoProjectActionAsync(request, token);
        }
        public Task<Wire.CreateProjectChatResponse> CreateProjectChatAsync(Wire.CreateProjectChatRequest request, CancellationToken token)
        {
            Chats.Add(request.Clone());
            return inner.CreateProjectChatAsync(request, token);
        }
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => inner.ListAsync(token);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => inner.ReadHistoryAsync(id, token);
        public IAsyncEnumerable<Wire.StreamProcessResponse> SendAsync(string id, string text, IReadOnlyList<Wire.InlineImage> images,
            string devWorkDir, CancellationToken token) => inner.SendAsync(id, text, images, devWorkDir, token);
        public IAsyncEnumerable<Wire.StreamProcessResponse> SendAsync(string id, string text, IReadOnlyList<Wire.InlineImage> images,
            CancellationToken token) => inner.SendAsync(id, text, images, token);
        public IAsyncEnumerable<Wire.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token) =>
            inner.SendAsync(id, text, token);
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }

    private sealed class PlainSession : IAgentSession
    {
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([Mine]);
        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield break;
        }
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
