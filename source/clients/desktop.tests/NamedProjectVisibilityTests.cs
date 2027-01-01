using Xunit;

namespace Cercano.Desktop.Tests;

/// <summary>
/// Named project groups show their first ten eligible (unarchived) chats regardless of age, so
/// chats filed from older history never arrive auto-hidden. Synthetic store, synthetic chats,
/// isolated HOME and a temporary navigation file per test.
/// </summary>
[Collection("Credential environment")]
public sealed class NamedProjectVisibilityTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private readonly IsolatedHome home = new();
    private string StorePath => Path.Combine(home.Folder.FullName, "nav", "chat-navigation.json");

    public void Dispose() => home.Dispose();

    private static ChatSummary[] Old(string prefix, int count, bool archived = false) =>
        Enumerable.Range(0, count).Select(i =>
            new ChatSummary($"{prefix}{i}", $"Synthetic {prefix}{i}", "/synthetic/repo", "", Now.AddDays(-40 - i), archived)).ToArray();

    private async Task<WorkspaceViewModel> Start(ProjectWorkspaceSession session)
    {
        var vm = new WorkspaceViewModel { LateTitleDelays = [] };
        await vm.ConfigureNavigationAsync("agent", new ChatNavigation(StorePath));
        await vm.LoadAsync(session, "fixture", default);
        await vm.HistoryLoaded;
        await vm.RefreshProjectsAsync();
        return vm;
    }

    private static string[] Rows(WorkspaceViewModel vm, string label) => vm.Sidebar
        .SkipWhile(r => !(r.ProjectHeader && r.Label == label)).Skip(1).TakeWhile(r => !r.Header)
        .Where(r => r.IsChat).Select(r => r.Chat!.Id).ToArray();

    private static SidebarEntry? Pager(WorkspaceViewModel vm, string id, bool fewer = false) =>
        vm.Sidebar.SingleOrDefault(r => r.Paging && r.PagingProject == WorkspaceViewModel.ProjectGroupKey(id) && r.ShowFewer == fewer);

    [Fact]
    public async Task OldChatsFiledByTheOrganizerAreVisibleAfterTheMoveAndOnReopen()
    {
        var store = new FakeProjectStore();
        var khalkulo = store.AddProject("Khalkulo");
        var chats = Old("k", 2);
        using var session = new ProjectWorkspaceSession(store) { Chats = chats, PinnedConversation = null };
        var vm = await Start(session);
        vm.ToggleProject(WorkspaceViewModel.ProjectGroupKey(khalkulo));
        Assert.Empty(Rows(vm, "Khalkulo"));

        foreach (var chat in chats)
            Assert.Equal(ProjectOutcome.Applied, await vm.ChangeProjectsAsync(ProjectChange.Move(chat.Id, khalkulo)));
        Assert.Equal(["k0", "k1"], Rows(vm, "Khalkulo"));
        Assert.Null(Pager(vm, khalkulo));

        var reopened = await Start(session);
        Assert.False(reopened.Sidebar.Single(r => r.Label == "Khalkulo").Collapsed);
        Assert.Equal(["k0", "k1"], Rows(reopened, "Khalkulo"));
        Assert.Null(Pager(reopened, khalkulo));
    }

    [Theory]
    [InlineData(2, 2, 0)]
    [InlineData(10, 10, 0)]
    [InlineData(11, 10, 1)]
    public async Task EachNamedProjectShowsItsFirstTenEligibleChatsIndependently(int count, int shown, int hidden)
    {
        var store = new FakeProjectStore();
        var alpha = store.AddProject("Alpha");
        var beta = store.AddProject("Beta");
        var alphaChats = Old("a", count);
        var betaChats = Old("b", 3);
        var archived = Old("z", 2, archived: true);
        foreach (var chat in alphaChats.Concat(archived)) store.ExternalMove(chat.Id, alpha);
        foreach (var chat in betaChats) store.ExternalMove(chat.Id, beta);
        using var session = new ProjectWorkspaceSession(store) { Chats = [.. alphaChats, .. betaChats, .. archived], PinnedConversation = null };
        var vm = await Start(session);
        vm.ToggleProject(WorkspaceViewModel.ProjectGroupKey(alpha));
        vm.ToggleProject(WorkspaceViewModel.ProjectGroupKey(beta));

        Assert.Equal(alphaChats.Take(shown).Select(c => c.Id), Rows(vm, "Alpha"));
        Assert.Equal(betaChats.Select(c => c.Id), Rows(vm, "Beta"));
        Assert.Null(Pager(vm, beta));
        // Explicit archive keeps archived members out of their project group.
        Assert.DoesNotContain(Rows(vm, "Alpha"), id => id.StartsWith('z'));
        if (hidden == 0)
        {
            Assert.Null(Pager(vm, alpha));
        }
        else
        {
            Assert.Equal($"Show {hidden} more · {hidden} hidden", Pager(vm, alpha)!.Label);
            Pager(vm, alpha)!.ChangePage();
            Assert.Equal(alphaChats.Select(c => c.Id), Rows(vm, "Alpha"));
            Assert.Null(Pager(vm, alpha));
            Pager(vm, alpha, fewer: true)!.ChangePage();
            Assert.Equal(alphaChats.Take(10).Select(c => c.Id), Rows(vm, "Alpha"));
        }

        // Search shows every match without paging; clearing it restores the page.
        vm.Query = "Synthetic a";
        Assert.Equal(alphaChats.Select(c => c.Id), Rows(vm, "Alpha"));
        Assert.DoesNotContain(vm.Sidebar, r => r.Paging);
        vm.Query = "";
        Assert.Equal(alphaChats.Take(shown).Select(c => c.Id), Rows(vm, "Alpha"));

        // Manual collapse still hides the group's rows.
        vm.ToggleProject(WorkspaceViewModel.ProjectGroupKey(alpha));
        Assert.True(vm.Sidebar.Single(r => r.Label == "Alpha").Collapsed);
        Assert.Empty(Rows(vm, "Alpha"));
        Assert.Null(Pager(vm, alpha));
    }
}
