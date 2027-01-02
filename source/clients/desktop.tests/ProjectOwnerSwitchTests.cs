using Xunit;

namespace Cercano.Desktop.Tests;

// Named projects belong to the agent store, not to the chat owner: switching between chats whose
// agents differ in age must never drop them. Synthetic store and sessions only, HOME isolated.
[Collection("Credential environment")]
public sealed class ProjectOwnerSwitchTests
{
    private static readonly ChatSummary[] Chats =
    [
        new("mine", "Mine", "/work/mine", "", DateTimeOffset.UnixEpoch),
        new("other", "Other", "/work/other", "", DateTimeOffset.UnixEpoch),
    ];

    private static ProjectWorkspaceSession Owner(FakeProjectStore store, string pin, bool older = false) =>
        new(store) { PinnedConversation = pin, Older = older, Chats = Chats };

    private static async Task<WorkspaceViewModel> Load(IAgentSession first, IAgentSession resumed, bool settle = true)
    {
        var vm = new WorkspaceViewModel { LateTitleDelays = [], ProjectRetryDelays = [], AdoptChat = _ => { } };
        vm.ResumeOwner = (_, _) => Task.FromResult(resumed);
        await vm.LoadAsync(first, "fixture", default);
        await vm.HistoryLoaded;
        if (settle) await vm.RefreshProjectsAsync();
        return vm;
    }

    private static async Task Resume(WorkspaceViewModel vm, string id)
    {
        vm.Selected = vm.Chats.Single(c => c.Id == id);
        await vm.HistoryLoaded;
        await vm.ResumeChat();
        await vm.HistoryLoaded;
        Assert.Equal(id, vm.Selected?.Id);
        Assert.False(vm.CanResumeChat); // the chat really is owned now
        await vm.RefreshProjectsAsync();
    }

    private static async Task SwitchTo(WorkspaceViewModel vm, string id)
    {
        vm.Selected = vm.Chats.Single(c => c.Id == id);
        await vm.HistoryLoaded;
        await vm.RefreshProjectsAsync();
    }

    private static void AssertNamed(WorkspaceViewModel vm, string name)
    {
        Assert.Equal(ProjectSupport.Supported, vm.ProjectSupport);
        Assert.Equal(name, Assert.Single(vm.Projects.Projects).Name);
        Assert.True(vm.NamedProjects);
        Assert.Contains(vm.Sidebar, e => e.ProjectHeader && e.ProjectName == name);
    }

    [Fact]
    public async Task OlderOwnerKeepsNamedProjectsAndRefreshWorksThereAndBack()
    {
        using var home = new IsolatedHome();
        var store = new FakeProjectStore();
        var alpha = store.AddProject("Alpha");
        using var capable = Owner(store, "mine");
        using var older = Owner(store, "other", older: true);
        var vm = await Load(capable, older);
        AssertNamed(vm, "Alpha");

        await Resume(vm, "other");
        AssertNamed(vm, "Alpha");
        store.ExternalMove("other", alpha); // filed elsewhere while the older chat is in front
        Assert.True(await vm.RefreshProjectsAsync());
        Assert.Equal(alpha, vm.Projects.ProjectOf("other"));

        await SwitchTo(vm, "mine");
        AssertNamed(vm, "Alpha");
        store.ExternalMove("mine", alpha);
        Assert.True(await vm.RefreshProjectsAsync());
        Assert.Equal(alpha, vm.Projects.ProjectOf("mine"));
    }

    [Fact]
    public async Task CapableOwnerAfterAnOlderFirstOwnerShowsNamedProjectsThereAndBack()
    {
        using var home = new IsolatedHome();
        var store = new FakeProjectStore();
        var alpha = store.AddProject("Alpha");
        using var older = Owner(store, "mine", older: true);
        using var capable = Owner(store, "other");
        var vm = await Load(older, capable);
        Assert.Equal(ProjectSupport.Unsupported, vm.ProjectSupport);

        await Resume(vm, "other");
        AssertNamed(vm, "Alpha");

        await SwitchTo(vm, "mine");
        store.ExternalMove("mine", alpha);
        Assert.True(await vm.RefreshProjectsAsync());
        AssertNamed(vm, "Alpha");
        Assert.Equal(alpha, vm.Projects.ProjectOf("mine"));
    }

    [Fact]
    public async Task DelayedFirstReadSurvivesSwitchingToAnOlderOwner()
    {
        using var home = new IsolatedHome();
        var store = new FakeProjectStore();
        store.AddProject("Alpha");
        using var capable = Owner(store, "mine");
        capable.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var older = Owner(store, "other", older: true);
        var vm = await Load(capable, older, settle: false);
        Assert.Equal(ProjectSupport.Unknown, vm.ProjectSupport);

        vm.Selected = vm.Chats.Single(c => c.Id == "other");
        await vm.HistoryLoaded;
        await vm.ResumeChat();
        await Task.Delay(50); // the older owner has answered; the capable one has not
        capable.Hold.SetResult();
        Assert.True(await vm.RefreshProjectsAsync());
        AssertNamed(vm, "Alpha");
        await SwitchTo(vm, "mine");
        AssertNamed(vm, "Alpha");
    }

    [Fact]
    public async Task OnlyOlderOwnersStayGroupedByFolder()
    {
        using var home = new IsolatedHome();
        var store = new FakeProjectStore();
        store.AddProject("Alpha");
        using var first = Owner(store, "mine", older: true);
        using var second = Owner(store, "other", older: true);
        var vm = await Load(first, second);
        await Resume(vm, "other");
        await SwitchTo(vm, "mine");
        Assert.Equal(ProjectSupport.Unsupported, vm.ProjectSupport);
        Assert.Empty(vm.Projects.Projects);
        Assert.False(vm.NamedProjects);
        Assert.Equal(ProjectOutcome.Unsupported, await vm.ChangeProjectsAsync(ProjectChange.Create("Beta")));
        Assert.Equal(0, store.Applies);
    }

    [Fact]
    public async Task ChangesGoThroughTheCapableConnectionWithoutChangingChatOwnership()
    {
        using var home = new IsolatedHome();
        var store = new FakeProjectStore();
        var alpha = store.AddProject("Alpha");
        using var capable = Owner(store, "mine");
        using var older = Owner(store, "other", older: true);
        var vm = await Load(capable, older);
        await Resume(vm, "other");

        Assert.Equal(ProjectOutcome.Applied, await vm.ChangeProjectsAsync(ProjectChange.Move("other", alpha)));
        Assert.Equal(alpha, vm.Projects.ProjectOf("other"));
        Assert.Equal(1, store.Applies);
        Assert.Equal("other", vm.Selected?.Id);
        Assert.Same(capable, Assert.Single(vm.RetainedSessions)); // still only the previous chat's owner
        Assert.Empty(capable.Sent);
    }

    [Fact]
    public async Task ChangeInFlightAcrossAnOwnerSwitchIsSuperseded()
    {
        using var home = new IsolatedHome();
        var store = new FakeProjectStore();
        var alpha = store.AddProject("Alpha");
        using var capable = Owner(store, "mine");
        using var older = Owner(store, "other", older: true);
        var vm = await Load(capable, older);
        vm.Selected = vm.Chats.Single(c => c.Id == "other");
        await vm.HistoryLoaded;
        capable.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var change = vm.ChangeProjectsAsync(ProjectChange.Move("other", alpha));
        await vm.ResumeChat();
        capable.Hold.SetResult();
        Assert.Equal(ProjectOutcome.Superseded, await change);
        await vm.RefreshProjectsAsync();
        AssertNamed(vm, "Alpha");
    }

    [Fact]
    public async Task LosingTheCapableConnectionKeepsGroupsButRefusesChanges()
    {
        using var home = new IsolatedHome();
        var store = new FakeProjectStore();
        store.AddProject("Alpha");
        using var capable = Owner(store, "mine");
        using var older = Owner(store, "other", older: true);
        var vm = await Load(capable, older);
        await Resume(vm, "other");
        Assert.True(vm.ForgetRetainedOwner(capable));

        Assert.False(await vm.RefreshProjectsAsync());
        AssertNamed(vm, "Alpha");
        Assert.Equal(ProjectOutcome.Unavailable, await vm.ChangeProjectsAsync(ProjectChange.Create("Beta")));
        Assert.Equal(0, store.Applies);
        AssertNamed(vm, "Alpha");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnotherStoreNeverShowsOrReceivesTheFirstStoresProjects(bool older)
    {
        using var home = new IsolatedHome();
        var a = new FakeProjectStore();
        a.AddProject("Alpha");
        a.AddProject("Alpha two"); // a higher revision than the other store's
        var b = new FakeProjectStore();
        b.AddProject("Beta");
        using var first = new ProjectWorkspaceSession(a) { Chats = Chats, ProjectStore = "store:a" };
        using var second = new ProjectWorkspaceSession(b) { PinnedConversation = "other", Chats = Chats, ProjectStore = "store:b", Older = older };
        var vm = await Load(first, second);
        await Resume(vm, "other");
        if (older)
        {
            Assert.Equal(ProjectSupport.Unsupported, vm.ProjectSupport);
            Assert.Empty(vm.Projects.Projects);
        }
        else AssertNamed(vm, "Beta");
        await vm.ChangeProjectsAsync(ProjectChange.Create("Gamma"));
        Assert.Equal(0, a.Applies);
        Assert.Equal(older ? 0 : 1, b.Applies);

        await SwitchTo(vm, "mine");
        Assert.Equal(["Alpha", "Alpha two"], vm.Projects.Projects.Select(p => p.Name));
    }
}
