using System.Runtime.CompilerServices;
using Xunit;

namespace Cercano.Desktop.Tests;

/// <summary>
/// Explicit project folds are device-local sidebar preferences: they survive a restart, stay
/// scoped to the agent identity, and selection, resume or search only reveal transiently.
/// Every test uses its own temporary store, never the user's preferences file.
/// </summary>
public sealed class SidebarProjectCollapseTests : IDisposable
{
    private const string Alpha = "/work/alpha";
    private const string Beta = "/work/beta";
    private readonly string root = Path.Combine(Path.GetTempPath(), $"cercano-collapse-{Guid.NewGuid():N}");
    private string StorePath => Path.Combine(root, "chat-navigation.json");

    private static readonly DateTimeOffset Activity = DateTimeOffset.UtcNow;
    private static readonly ChatSummary[] Chats =
    [
        new("a1", "Alpha 1", Alpha, "", Activity), new("a2", "Alpha 2", Alpha, "", Activity),
        new("b1", "Beta 1", Beta, "", Activity), new("b2", "Beta 2", Beta, "", Activity)
    ];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecentsPrecedeProjectGroupsAndFollowPinnedWhenPresent(bool pinLatest)
    {
        var vm = await Start();
        foreach (var id in new[] { "a2", "b2", "b1" })
            vm.OpenChat(vm.Chats.Single(c => c.Id == id));
        await vm.HistoryLoaded;
        if (pinLatest) vm.TogglePin(vm.Chats.Single(c => c.Id == "b1"));

        string[] expected = pinLatest
            ? ["PINNED", "b1", "RECENTS", "b2", "a2", Alpha, "a1", "a2", Beta, "b2"]
            : ["RECENTS", "b1", "b2", "a2", Alpha, "a1", "a2", Beta, "b1", "b2"];
        Assert.Equal(expected, vm.Sidebar.Select(row => row.Chat?.Id ?? row.Label));
    }

    [Fact]
    public async Task ExplicitCollapseSurvivesRestart()
    {
        var first = await Start();
        first.ToggleProject(Beta);
        Assert.True(Header(first, Beta).Collapsed);

        var restarted = await Start();
        Assert.True(Header(restarted, Beta).Collapsed);
        Assert.False(Header(restarted, Alpha).Collapsed);
        Assert.DoesNotContain(restarted.Sidebar, r => r.Chat?.Project == Beta);

        restarted.ToggleProject(Beta);
        Assert.False(Header(await Start(), Beta).Collapsed);
    }

    [Fact]
    public async Task CollapseIsScopedToTheAgentIdentity()
    {
        (await Start("agent-one")).ToggleProject(Beta);
        Assert.False(Header(await Start("agent-two"), Beta).Collapsed);
        Assert.True(Header(await Start("agent-one"), Beta).Collapsed);
    }

    [Fact]
    public async Task SelectionRevealsTransientlyAndALaterExplicitCollapseWins()
    {
        (await Start()).ToggleProject(Beta);

        var vm = await Start();
        vm.Selected = vm.Chats.Single(c => c.Id == "b2");
        Assert.False(Header(vm, Beta).Collapsed);
        Assert.Contains(vm.Sidebar, r => r.Chat?.Id == "b2");
        // Revealing the active chat is not an explicit expand: the saved fold remains.
        Assert.True(Header(await Start(), Beta).Collapsed);

        // Toggling another project must not persist the transient reveal.
        vm.ToggleProject(Alpha);
        var after = await Start();
        Assert.True(Header(after, Alpha).Collapsed);
        Assert.True(Header(after, Beta).Collapsed);

        // An explicit collapse after the reveal wins and is saved.
        vm.ToggleProject(Beta); // shown by the reveal → this click folds it
        Assert.True(Header(vm, Beta).Collapsed);
        Assert.True(Header(await Start(), Beta).Collapsed);
    }

    [Fact]
    public async Task ActiveOwnerChatIsRevealedOnStartupWhateverTheConfigureOrder()
    {
        (await Start()).ToggleProject(Beta);

        // Production order: navigation first, then the agent's pinned owner chat is selected.
        var production = new WorkspaceViewModel();
        await production.ConfigureNavigationAsync("agent", new ChatNavigation(StorePath));
        await production.LoadAsync(new Session(Chats, "b1"), "fixture", default);
        Assert.False(Header(production, Beta).Collapsed);
        Assert.Contains(production.Sidebar, r => r.Chat?.Id == "b1");

        // Reverse order: a chat is already active when the saved folds arrive.
        var reverse = new WorkspaceViewModel();
        await reverse.LoadAsync(new Session(Chats, "b1"), "fixture", default);
        await reverse.ConfigureNavigationAsync("agent", new ChatNavigation(StorePath));
        Assert.False(Header(reverse, Beta).Collapsed);
        Assert.Contains(reverse.Sidebar, r => r.Chat?.Id == "b1");

        Assert.True(Header(await Start(), Beta).Collapsed);
    }

    [Fact]
    public async Task SearchRevealsWithoutClearingTheSavedFold()
    {
        (await Start()).ToggleProject(Beta);
        var vm = await Start();
        vm.Query = "Beta";
        Assert.False(Header(vm, Beta).Collapsed);
        Assert.Contains(vm.Sidebar, r => r.Chat?.Id == "b1");
        vm.Query = "";
        Assert.True(Header(vm, Beta).Collapsed);
        Assert.True(Header(await Start(), Beta).Collapsed);
    }

    [Fact]
    public void StoreKeepsFoldsThroughPruneAndDeleteAndReadsLegacyFiles()
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(StorePath, """{"agent":{"Pins":["a1"],"Recents":["b1"]}}""");
        var legacy = new ChatNavigation(StorePath).Get("agent");
        Assert.Equal(["a1"], legacy.Pins);
        Assert.Empty(legacy.CollapsedProjects);

        var store = new ChatNavigation(StorePath);
        store.SetProjectCollapsed("agent", Beta, true);
        store.SetProjectCollapsed("agent", "", true);
        store.SetProjectCollapsed("agent", Beta, true);
        store.PruneStale("agent", []);
        store.RemoveDeleted("agent", "a1");
        var reopened = new ChatNavigation(StorePath).Get("agent");
        Assert.Empty(reopened.Pins);
        Assert.Empty(reopened.Recents);
        Assert.Equal([Beta, ""], reopened.CollapsedProjects);

        store.SetProjectCollapsed("agent", Beta, false);
        store.SetProjectCollapsed("agent", "", false);
        Assert.DoesNotContain("\"agent\"", File.ReadAllText(StorePath));
    }

    private async Task<WorkspaceViewModel> Start(string identity = "agent")
    {
        var vm = new WorkspaceViewModel();
        await vm.ConfigureNavigationAsync(identity, new ChatNavigation(StorePath));
        await vm.LoadAsync(new Session(Chats, null), "fixture", default);
        return vm;
    }

    private static SidebarEntry Header(WorkspaceViewModel vm, string project) =>
        vm.Sidebar.Single(r => r.ProjectKey == project);

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private sealed class Session(IReadOnlyList<ChatSummary> chats, string? pin) : IAgentSession, ITurnSession
    {
        public string? PinnedConversation => pin;
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult(chats);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield break;
        }

        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token) =>
            throw new NotSupportedException();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
