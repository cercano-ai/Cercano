using System.Runtime.CompilerServices;
using Xunit;

namespace Cercano.Desktop.Tests;

public sealed class SidebarDisplayTests : IDisposable
{
    private const string Alpha = "/synthetic/alpha";
    private const string Beta = "/synthetic/beta";
    private readonly string root = Path.Combine(Path.GetTempPath(), $"cercano-sidebar-display-{Guid.NewGuid():N}");

    [Fact]
    public async Task BothSidebarCopiesFollowTheActiveChatWhenSwitching()
    {
        var first = Chat("first", Alpha);
        var second = Chat("second", Alpha);
        var vm = await Start([first, second]);
        vm.OpenChat(second);
        await vm.HistoryLoaded;
        vm.OpenChat(first);
        await vm.HistoryLoaded;

        AssertSelection(first.Id);
        vm.Selected = second;
        await vm.HistoryLoaded;
        AssertSelection(second.Id);

        void AssertSelection(string activeId)
        {
            var copies = vm.Sidebar.Where(r => r.IsChat).ToArray();
            Assert.Equal(4, copies.Length);
            foreach (var chat in new[] { first, second })
                Assert.Equal(new[] { true, false }, copies.Where(r => r.Chat?.Id == chat.Id).Select(r => r.HasProjectCopy));
            var flags = string.Join(", ", copies.Select(r =>
                $"{r.Chat!.Id}/{(r.HasProjectCopy ? "Recents" : "folder")}: Selected={r.Selected}, HasProjectCopy={r.HasProjectCopy}"));
            Assert.True(copies.All(r => r.Selected == (r.Chat!.Id == activeId)), flags);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProjectPageIsStableAndKeepsOlderOrUnknownActiveChatWithinTen(bool dated)
    {
        var now = DateTimeOffset.UtcNow;
        var recent = Enumerable.Range(0, 12).Select(i => Chat($"a{i}", Alpha, now.AddDays(-(i / 2)))).ToArray();
        var active = Chat("active", Alpha, dated ? now.AddDays(-31) : null);
        var old = Chat("old", Alpha, now.AddDays(-40));
        var unknown = Chat("unknown", Alpha);
        var nearCutoff = Chat("near-cutoff", Beta, now.AddDays(-29));
        var beyondCutoff = Chat("beyond-cutoff", Beta, now.AddDays(-31));
        var vm = await Start([unknown, old, .. recent.Reverse(), active, beyondCutoff, nearCutoff]);
        OpenFolders(vm, Alpha, Beta); // Folders start folded; paging applies to opened ones.
        var sorted = recent.Reverse().OrderByDescending(c => c.LastActivity).Select(c => c.Id).ToArray();
        Assert.Equal(sorted.Take(10), Rows(vm, Alpha));
        Assert.Equal([nearCutoff.Id], Rows(vm, Beta));
        Assert.Equal("Show 5 more · 5 hidden", Page(vm, Alpha).Label);

        vm.OpenChat(active);
        await vm.HistoryLoaded;
        Assert.Equal(sorted.Take(9).Append(active.Id), Rows(vm, Alpha));
        Assert.Equal(new[] { (active.Id, true), (active.Id, false) },
            vm.Sidebar.Where(r => r.Selected).Select(r => (r.Chat!.Id, r.HasProjectCopy)));

        Page(vm, Alpha).ChangePage();
        Assert.Equal(sorted.Concat(dated ? ["active", "old", "unknown"] : new[] { "old", "unknown", "active" }), Rows(vm, Alpha));
        Assert.Equal(new[] { active.Id, active.Id }, vm.Sidebar.Where(r => r.Selected).Select(r => r.Chat?.Id));
        Page(vm, Alpha, fewer: true).ChangePage();
        Assert.Equal(sorted.Take(9).Append(active.Id), Rows(vm, Alpha));
        Assert.Equal(active.Id, vm.Selected?.Id);
    }

    [Fact]
    public async Task QuietProjectsPageIndependentlyAndSearchLeavesPagingAndFoldsAlone()
    {
        var now = DateTimeOffset.UtcNow;
        var older = Enumerable.Range(0, 21).Select(i => Chat($"a{i}", Alpha, now.AddDays(-31 - i))).ToArray();
        var vm = await Start([Chat("unknown", Alpha), .. older.Reverse(), Chat("quiet", Beta)]);
        OpenFolders(vm, Alpha, Beta);
        Assert.Equal(["unknown"], Rows(vm, Alpha));
        Assert.Equal(["quiet"], Rows(vm, Beta));
        Assert.Equal("Show 10 more · 21 hidden", Page(vm, Alpha).Label);
        Assert.DoesNotContain(vm.Sidebar, r => r.Paging && r.PagingProject == Beta);
        Page(vm, Alpha).ChangePage();
        Assert.Equal(older.Take(10).Select(c => c.Id).Append("unknown"), Rows(vm, Alpha));
        Assert.Equal(["quiet"], Rows(vm, Beta));
        Assert.Equal("Show 10 more · 11 hidden", Page(vm, Alpha).Label);
        vm.ToggleProject(Beta);

        vm.Query = "Fixture";
        Assert.DoesNotContain(vm.Sidebar, r => r.Paging || r.Collapsed);
        Assert.Equal(older.Select(c => c.Id).Append("unknown"), Rows(vm, Alpha));
        Assert.Equal(["quiet"], Rows(vm, Beta));
        vm.Query = "";
        Assert.True(vm.Sidebar.Single(r => r.ProjectKey == Beta).Collapsed);
        Assert.Equal(older.Take(10).Select(c => c.Id).Append("unknown"), Rows(vm, Alpha));

        Page(vm, Alpha).ChangePage();
        Assert.Equal("Show 1 more · 1 hidden", Page(vm, Alpha).Label);
        Page(vm, Alpha).ChangePage();
        Assert.Equal(older.Select(c => c.Id).Append("unknown"), Rows(vm, Alpha));
        Assert.DoesNotContain(vm.Sidebar, r => r.Paging && !r.ShowFewer);
        Page(vm, Alpha, fewer: true).ChangePage();
        Assert.Equal(["unknown"], Rows(vm, Alpha));
    }

    [Fact]
    public async Task UnknownDatesFillRemainingSlotsAfterRecentChatsAndStayVisibleWhenPaging()
    {
        var now = DateTimeOffset.UtcNow;
        var recent = new[] { Chat("newest", Alpha, now), Chat("recent", Alpha, now.AddDays(-29)) };
        var older = Enumerable.Range(0, 11).Select(i => Chat($"old{i}", Alpha, now.AddDays(-31 - i))).ToArray();
        var unknown = Enumerable.Range(0, 9).Select(i => Chat($"unknown{i}", Alpha)).ToArray();
        var vm = await Start([.. unknown, recent[1], .. older.Reverse(), recent[0]]);
        OpenFolders(vm, Alpha);
        var baseIds = recent.Concat(unknown.Take(8)).Select(c => c.Id).ToArray();
        Assert.Equal(baseIds, Rows(vm, Alpha));
        Assert.Equal("Show 10 more · 12 hidden", Page(vm, Alpha).Label);

        Page(vm, Alpha).ChangePage();
        Assert.Equal(recent.Concat(older.Take(10)).Concat(unknown.Take(8)).Select(c => c.Id), Rows(vm, Alpha));
        Assert.Equal("Show 2 more · 2 hidden", Page(vm, Alpha).Label);
        Page(vm, Alpha).ChangePage();
        Assert.Equal(recent.Concat(older).Concat(unknown).Select(c => c.Id), Rows(vm, Alpha));
        Assert.DoesNotContain(vm.Sidebar, r => r.Paging && !r.ShowFewer);
        Page(vm, Alpha, fewer: true).ChangePage();
        Assert.Equal(baseIds, Rows(vm, Alpha));
    }

    [Fact]
    public async Task UnlimitedPinsAndPagedRecentsKeepTheirOwnOrder()
    {
        var now = DateTimeOffset.UtcNow;
        var chats = Enumerable.Range(0, 25).Select(i => Chat($"a{i}", Alpha, now.AddMinutes(-i))).ToArray();
        var vm = await Start(chats);
        foreach (var chat in chats.Take(13)) vm.TogglePin(chat);
        foreach (var chat in chats.Skip(12)) vm.OpenChat(chat);
        await vm.HistoryLoaded;
        Assert.Equal(chats.Take(13).Select(c => c.Id), vm.Sidebar.Where(r => r.Pinned).Select(r => r.Chat?.Id));
        var expected = chats.Skip(13).Reverse().Select(c => c.Id).ToArray();
        Assert.Equal(expected.Take(8), Rows(vm, "RECENTS"));
        Assert.Equal("Show 4 more · 4 hidden", Page(vm, null).Label);
        Page(vm, null).ChangePage();
        Assert.Equal(expected, Rows(vm, "RECENTS"));
        Assert.Equal(10, Rows(vm, Alpha).Length);
        Assert.Equal(new[] { "a24", "a24" }, vm.Sidebar.Where(r => r.Selected).Select(r => r.Chat?.Id));
        vm.Query = "Fixture";
        Assert.DoesNotContain(vm.Sidebar, r => r.Label == "RECENTS");
        vm.Query = "";
        Assert.Equal(expected, Rows(vm, "RECENTS"));
        Page(vm, null, fewer: true).ChangePage();
        Assert.Equal(expected.Take(8), Rows(vm, "RECENTS"));
        Assert.Equal("a24", vm.Selected?.Id);
    }

    private static ChatSummary Chat(string id, string project, DateTimeOffset? activity = null) =>
        new(id, $"Fixture {id}", project, "", activity);

    private static string[] Rows(WorkspaceViewModel vm, string section) => vm.Sidebar
        .SkipWhile(r => !r.Header || r.Label != section).Skip(1).TakeWhile(r => !r.Header)
        .Where(r => r.IsChat).Select(r => r.Chat!.Id).ToArray();

    private static void OpenFolders(WorkspaceViewModel vm, params string[] projects)
    {
        foreach (var project in projects)
        {
            Assert.True(vm.Sidebar.Single(r => r.ProjectKey == project).Collapsed);
            vm.ToggleProject(project);
        }
    }

    private static SidebarEntry Page(WorkspaceViewModel vm, string? project, bool fewer = false) =>
        vm.Sidebar.Single(r => r.Paging && r.PagingProject == project && r.ShowFewer == fewer);

    private async Task<WorkspaceViewModel> Start(ChatSummary[] chats)
    {
        var vm = new WorkspaceViewModel();
        await vm.ConfigureNavigationAsync("synthetic", new ChatNavigation(Path.Combine(root, "navigation.json")));
        await vm.LoadAsync(new Session(chats), "fixture", default);
        return vm;
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private sealed class Session(ChatSummary[] chats) : IAgentSession
    {
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ChatSummary>>(chats);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield break;
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
