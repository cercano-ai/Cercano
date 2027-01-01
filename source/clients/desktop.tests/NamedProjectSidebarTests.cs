using Xunit;

namespace Cercano.Desktop.Tests;

/// <summary>
/// Phase 3 item 1: the sidebar groups by agent project membership (Projects, then Unfiled)
/// when the agent supports projects and keeps folder groups otherwise. Synthetic store,
/// synthetic chats, isolated HOME and a temporary navigation file per test.
/// </summary>
[Collection("Credential environment")]
public sealed class NamedProjectSidebarTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    // Cross-directory: one project spans two folders; one folder spans a project and Unfiled.
    private static readonly ChatSummary[] Chats =
    [
        new("mine", "Mine", "/work/repo-a", "", Now),
        new("a2", "Second in repo A", "/work/repo-a", "", Now.AddMinutes(-1)),
        new("b1", "Repo B worktree", "/work/repo-b", "", Now.AddMinutes(-2)),
        new("loose", "Loose chat", "/work/repo-b", "", Now.AddMinutes(-3)),
        new("old", "Archived one", "/work/repo-a", "", Now.AddMinutes(-4), Archived: true),
    ];

    private readonly IsolatedHome home = new();
    private string StorePath => Path.Combine(home.Folder.FullName, "nav", "chat-navigation.json");

    public void Dispose() => home.Dispose();

    private async Task<WorkspaceViewModel> Start(ProjectWorkspaceSession session, string identity = "agent")
    {
        var vm = new WorkspaceViewModel { LateTitleDelays = [] };
        await vm.ConfigureNavigationAsync(identity, new ChatNavigation(StorePath));
        await vm.LoadAsync(session, "fixture", default);
        await vm.HistoryLoaded;
        await vm.RefreshProjectsAsync();
        return vm;
    }

    private static ProjectWorkspaceSession Session(FakeProjectStore store, bool older = false, string? pin = null) =>
        new(store) { Older = older, Chats = Chats, PinnedConversation = pin };

    private static (FakeProjectStore Store, string Alpha, string Empty) Filed()
    {
        var store = new FakeProjectStore();
        var alpha = store.AddProject("Alpha");
        var empty = store.AddProject("Empty project", "/work/empty");
        store.ExternalMove("mine", alpha);
        store.ExternalMove("b1", alpha);
        store.ExternalMove("old", alpha);
        return (store, alpha, empty);
    }

    private static SidebarEntry Header(WorkspaceViewModel vm, string label) =>
        vm.Sidebar.Single(r => r.ProjectHeader && r.Label == label);

    private static string[] Rows(WorkspaceViewModel vm) =>
        vm.Sidebar.Select(r => r.Chat?.Id ?? (r.ProjectHeader ? $"[{r.Label}{(r.Collapsed ? "+" : "-")}]" : r.Label)).ToArray();

    [Fact]
    public async Task OlderAgentKeepsFolderGroupsAndShowsNoNamedGroups()
    {
        using var session = Session(new(), older: true);
        var vm = await Start(session);
        Assert.Equal(ProjectSupport.Unsupported, vm.ProjectSupport);
        Assert.False(vm.NamedProjects);
        var headers = vm.Sidebar.Where(r => r.ProjectHeader).ToArray();
        Assert.Equal(["/work/repo-a", "/work/repo-b"], headers.Select(h => h.ProjectKey));
        Assert.All(headers, h => Assert.False(h.NamedGroup));
        Assert.DoesNotContain(vm.Sidebar, r => r.Label == "Unfiled");
        Assert.Equal("repo-a", headers[0].ProjectName); // folder rows keep their folder name
    }

    [Fact]
    public async Task SupportedAgentShowsProjectsByNameIncludingEmptyThenUnfiledAllClosed()
    {
        var (store, alpha, empty) = Filed();
        using var session = Session(store);
        var vm = await Start(session);
        Assert.True(vm.NamedProjects);
        Assert.Equal(["PROJECTS", "[Alpha+]", "[Empty project+]", "[Unfiled+]", "Archived"], Rows(vm));
        var header = Header(vm, "Alpha");
        Assert.True(header.NamedGroup);
        Assert.Equal(alpha, header.ProjectId);
        Assert.Equal("Alpha", header.ProjectName);
        Assert.Null(header.ProjectPath); // an identity, never a folder path
        Assert.Equal(empty, Header(vm, "Empty project").ProjectId);
        Assert.True(Header(vm, "Unfiled").UnfiledGroup);
        Assert.False(File.Exists(StorePath)); // rendering defaults writes nothing

        vm.ToggleProject(WorkspaceViewModel.ProjectGroupKey(alpha));
        vm.ToggleProject(WorkspaceViewModel.UnfiledGroupKey);
        // Membership, not folder: Alpha spans repo-a and repo-b; repo-b's other chat is Unfiled.
        Assert.Equal(["PROJECTS", "[Alpha-]", "mine", "b1", "[Empty project+]", "[Unfiled-]", "a2", "loose", "Archived"], Rows(vm));
        Assert.Equal("/work/repo-b", vm.Chats.Single(c => c.Id == "b1").Project); // directory untouched
        Assert.Equal(alpha, vm.Sidebar.Single(r => r.Chat?.Id == "b1").ChatProjectId);
        Assert.Null(vm.Sidebar.Single(r => r.Chat?.Id == "a2").ChatProjectId);
    }

    [Fact]
    public async Task ExpansionIsKeyedPerAgentAndProjectIdAndSurvivesRenameAndRestart()
    {
        var (store, alpha, _) = Filed();
        using var session = Session(store);
        var vm = await Start(session);
        vm.ToggleProject(WorkspaceViewModel.ProjectGroupKey(alpha));
        Assert.False(Header(vm, "Alpha").Collapsed);

        Assert.Equal(ProjectOutcome.Applied, await vm.ChangeProjectsAsync(ProjectChange.Rename(alpha, "Renamed")));
        Assert.False(Header(vm, "Renamed").Collapsed); // choice follows the ID through rename

        var restarted = await Start(session);
        Assert.False(Header(restarted, "Renamed").Collapsed);
        Assert.True(Header(restarted, "Unfiled").Collapsed);
        Assert.True(Header(await Start(session, "other-agent"), "Renamed").Collapsed);

        // A project created later starts closed; an explicit close is saved too.
        Assert.Equal(ProjectOutcome.Applied, await restarted.ChangeProjectsAsync(ProjectChange.Create("Zeta")));
        Assert.True(Header(restarted, "Zeta").Collapsed);
        restarted.ToggleProject(WorkspaceViewModel.ProjectGroupKey(alpha));
        Assert.True(Header(await Start(session), "Renamed").Collapsed);
    }

    [Fact]
    public async Task FolderAndNamedFoldsAreIndependent()
    {
        var (store, alpha, _) = Filed();
        using (var older = Session(store, older: true))
            (await Start(older)).ToggleProject("/work/repo-a"); // a folder unfold from an older agent
        using var session = Session(store);
        var vm = await Start(session);
        Assert.True(Header(vm, "Alpha").Collapsed);
        Assert.True(Header(vm, "Unfiled").Collapsed);
        using var again = Session(store, older: true);
        Assert.False((await Start(again)).Sidebar.Single(r => r.ProjectKey == "/work/repo-a").Collapsed);
        _ = alpha;
    }

    [Fact]
    public async Task PinsRecentsAndArchiveKeepTheirBehaviourWithMembership()
    {
        var (store, alpha, _) = Filed();
        using var session = Session(store);
        var vm = await Start(session);
        vm.ToggleProject(WorkspaceViewModel.ProjectGroupKey(alpha));
        vm.TogglePin(vm.Chats.Single(c => c.Id == "b1"));
        vm.OpenChat(vm.Chats.Single(c => c.Id == "loose"));
        vm.ToggleArchivedSection();
        var rows = Rows(vm);
        Assert.Equal(["PINNED", "b1", "RECENTS", "loose", "PROJECTS", "[Alpha-]", "mine", "[Empty project+]", "[Unfiled-]", "a2", "loose", "Archived", "old"],
            rows);
        // Archived chats keep membership but stay in Archived, not in their project group.
        Assert.Equal(alpha, vm.Projects.ProjectOf("old"));
        Assert.Equal(alpha, vm.Sidebar.Single(r => r.Chat?.Id == "old").ChatProjectId);
        // The Recents copy defers scrolling to the group copy, as for folders.
        Assert.True(vm.Sidebar.First(r => r.Chat?.Id == "loose").HasProjectCopy);
    }

    [Fact]
    public async Task SearchMatchesProjectNamesRevealsWithoutSavingAndHidesNonMatchingEmptyProjects()
    {
        var (store, _, _) = Filed();
        using var session = Session(store);
        var vm = await Start(session);
        vm.Query = "alpha";
        Assert.Equal(["PROJECTS", "[Alpha-]", "mine", "b1", "Archived", "old"], Rows(vm));
        vm.Query = "empty";
        Assert.Equal(["PROJECTS", "[Empty project-]"], Rows(vm));
        vm.Query = "loose";
        Assert.Equal(["PROJECTS", "[Unfiled-]", "loose"], Rows(vm));
        vm.Query = "";
        Assert.All(vm.Sidebar.Where(r => r.ProjectHeader), h => Assert.True(h.Collapsed));
        Assert.False(File.Exists(StorePath));
    }

    [Fact]
    public async Task OtherClientsFilingRegroupsOnRefreshAndRevealFollowsTheActiveChat()
    {
        var store = new FakeProjectStore();
        var alpha = store.AddProject("Alpha");
        using var session = Session(store, pin: "mine");
        var vm = await Start(session);
        Assert.Equal("mine", vm.Selected!.Id);
        // The owner chat was revealed under its folder before the snapshot; it follows into Unfiled.
        Assert.False(Header(vm, "Unfiled").Collapsed);
        Assert.Contains(vm.Sidebar, r => r.Chat?.Id == "mine");

        store.ExternalMove("mine", alpha);
        store.ExternalMove("a2", alpha);
        await vm.RefreshMetadataAsync();
        Assert.False(Header(vm, "Alpha").Collapsed); // active chat stays visible after filing elsewhere
        Assert.Equal(["mine"], vm.Sidebar.SkipWhile(r => r.Label != "Alpha").Skip(1).TakeWhile(r => r.IsChat)
            .Where(r => r.Chat!.Id == "mine").Select(r => r.Chat!.Id));
        Assert.Equal("mine", vm.Selected!.Id);
        // Transient: neither reveal was saved.
        Assert.True(Header(await Start(Session(store)), "Alpha").Collapsed);

        // Explicit collapse of the revealed group wins until the next selection.
        vm.ToggleProject(WorkspaceViewModel.ProjectGroupKey(alpha));
        Assert.True(Header(vm, "Alpha").Collapsed);
        await vm.RefreshProjectsAsync();
        Assert.True(Header(vm, "Alpha").Collapsed);
    }

    [Fact]
    public async Task RunningChatKeepsStreamingWhileItsGroupChangesAndAttentionIsPerChat()
    {
        var store = new FakeProjectStore();
        var alpha = store.AddProject("Alpha");
        using var session = Session(store, pin: "mine");
        var vm = await Start(session);
        vm.Draft = "go";
        var turn = vm.Submit();
        await session.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var transcript = vm.Transcript;

        Assert.Equal(ProjectOutcome.Applied, await vm.ChangeProjectsAsync(ProjectChange.Move("mine", alpha)));
        Assert.True(vm.CanStop);
        Assert.Same(transcript, vm.Transcript);
        Assert.Contains(vm.Sidebar, r => r.Chat?.Id == "mine" && r.ChatProjectId == alpha);
        // Background attention is keyed by chat, not by group: regrouping changes nothing.
        Assert.False(vm.HasPendingInput);
        Assert.All(vm.Sidebar.Where(r => r.IsChat), r => Assert.False(vm.NeedsInput(r.Chat!.Id)));

        session.FinishTurn();
        await turn;
        Assert.Equal(["go"], session.Sent);
    }

    [Fact]
    public async Task WaitingChatsNameTheirAgentProjectAndOpenWithoutUnfoldingIt()
    {
        var store = new FakeProjectStore();
        var alpha = store.AddProject("Alpha");
        store.ExternalMove("b1", alpha);
        using var session = Session(store);
        session.Chats = Chats.Select(c => c with { Paused = c.Id is "b1" or "loose" }).ToArray();
        var vm = await Start(session);
        Assert.Equal(["Alpha · Paused", "Unfiled · Paused"], vm.WaitingChats.Select(e => e.WaitingDetail));
        Assert.DoesNotContain(vm.Sidebar, e => e.Chat?.Id is "b1" or "loose");
        Assert.True(Header(vm, "Alpha").Collapsed);

        vm.WaitingChats[0].Open();
        await vm.HistoryLoaded;
        Assert.Equal("b1", vm.Selected?.Id);
        await vm.RefreshProjectsAsync();
        Assert.True(Header(vm, "Alpha").Collapsed);

        // Filing it elsewhere updates the row in place.
        Assert.Equal(ProjectOutcome.Applied, await vm.ChangeProjectsAsync(ProjectChange.Move("loose", alpha)));
        Assert.Equal(["Alpha · Paused", "Alpha · Paused"], vm.WaitingChats.Select(e => e.WaitingDetail));
        Assert.True(Header(vm, "Alpha").Collapsed);
    }

    [Fact]
    public async Task ProjectSupportLostFallsBackToFoldersWithoutLosingSavedNamedFolds()
    {
        var (store, alpha, _) = Filed();
        using var session = Session(store);
        var vm = await Start(session);
        vm.ToggleProject(WorkspaceViewModel.ProjectGroupKey(alpha));
        using var older = Session(store, older: true);
        var fallback = await Start(older);
        Assert.False(fallback.NamedProjects);
        Assert.DoesNotContain(fallback.Sidebar, r => r.NamedGroup);
        Assert.False(Header(await Start(session), "Alpha").Collapsed);
    }
}
