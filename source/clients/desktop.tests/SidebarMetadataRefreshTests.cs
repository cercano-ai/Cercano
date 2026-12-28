using Grpc.Core;
using System.Runtime.CompilerServices;
using Xunit;

namespace Cercano.Desktop.Tests;

public sealed class SidebarMetadataRefreshTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), $"cercano-sidebar-refresh-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(directory, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    [Fact]
    public async Task LateGeneratedTitleReachesSidebarAfterTurnWithoutReload()
    {
        var session = new Session();
        var (model, gates) = await LoadWithGatedDelays(session);
        var rows = model.Transcript;
        var load = model.HistoryLoaded;
        await Send(model);
        // Probe: the post-turn read still returns the provisional first-prompt title.
        Assert.Equal("Owner chat", Label(model, "mine"));
        model.Draft = "Unsent draft";

        session.Titles["mine"] = "Generated title";
        await Release(gates, 0);
        Assert.Equal("Generated title", Label(model, "mine"));
        Assert.Equal("Generated title", model.Title);
        Assert.Equal("Unsent draft", model.Draft);
        Assert.Same(rows, model.Transcript);
        Assert.Same(load, model.HistoryLoaded);
        Assert.Equal(2, session.Reads);
    }

    [Fact]
    public async Task LateReadNeverOverwritesManualRename()
    {
        var session = new Session();
        var (model, gates) = await LoadWithGatedDelays(session);
        await Send(model);
        var rename = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.RenameResult = rename.Task;
        var renaming = model.RenameAsync(model.Selected!, "My name");
        session.Titles["mine"] = "Generated title"; // generated before the rename reached the agent
        await Release(gates, 0);
        Assert.Equal("Owner chat", Label(model, "mine"));
        rename.SetResult(true);
        Assert.True(await renaming);
        Assert.Equal("My name", Label(model, "mine"));
    }

    [Fact]
    public async Task ReactivationMergesOtherClientChangesKeepingSelectionDraftAndScroll()
    {
        var session = new Session();
        var model = await Load(session);
        model.OpenChat(model.Chats.Single(c => c.Id == "other"));
        await model.HistoryLoaded;
        var rows = model.Transcript;
        var load = model.HistoryLoaded;
        model.Draft = "Keep me";
        var bookmark = ("row-1", 12.5);
        rows.ScrollBookmark = bookmark;

        session.Titles["other"] = "Renamed elsewhere";
        session.Extra = [new("new", "Created elsewhere", "/p", "", FirstActivity)];
        model.MetadataRefreshInterval = TimeSpan.Zero;
        await model.RefreshOnActivationAsync();

        Assert.Equal("other", model.Selected?.Id);
        Assert.Equal("Renamed elsewhere", model.Title);
        Assert.Equal("Renamed elsewhere", Label(model, "other"));
        Assert.Equal("Created elsewhere", Label(model, "new"));
        Assert.Equal("Keep me", model.Draft);
        Assert.Same(rows, model.Transcript);
        Assert.Same(load, model.HistoryLoaded);
        Assert.Equal(bookmark, rows.ScrollBookmark);
        Assert.Equal(1, session.HistoryReads["other"]);
    }

    [Fact]
    public async Task ActivationIsThrottledAndCoalesced()
    {
        var session = new Session();
        var model = await Load(session);
        model.MetadataRefreshInterval = TimeSpan.FromHours(1);
        await model.RefreshOnActivationAsync(); // just loaded: throttled
        Assert.Equal(1, session.Lists);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.ListGate = gate.Task;
        var first = model.RefreshMetadataAsync();
        var second = model.RefreshMetadataAsync();
        Assert.Same(first, second);
        gate.SetResult();
        await first;
        Assert.Equal(2, session.Lists);
    }

    [Fact]
    public async Task PendingManualRenameWinsOverListTitle()
    {
        var session = new Session();
        var model = await Load(session);
        var rename = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.RenameResult = rename.Task;
        var renaming = model.RenameAsync(model.Selected!, "Local name");
        session.Titles["mine"] = "Stale server title";
        await model.RefreshMetadataAsync();
        Assert.Equal("Owner chat", Label(model, "mine"));
        rename.SetResult(true);
        Assert.True(await renaming);
        Assert.Equal("Local name", Label(model, "mine"));
    }

    [Fact]
    public async Task CompleteInventoryPrunesConfirmedStaleRecentsAndPins()
    {
        var session = new Session();
        var navigation = new ChatNavigation(Path.Combine(directory, "nav.json"));
        var model = await Load(session, navigation);
        model.OpenChat(model.Chats.Single(c => c.Id == "other"));
        model.TogglePin(model.Chats.Single(c => c.Id == "other"));
        await model.HistoryLoaded;
        model.Selected = model.Chats.Single(c => c.Id == "mine"); // owner stays selected

        session.Hidden.Add("other"); // deleted by another client
        await model.RefreshMetadataAsync();

        Assert.DoesNotContain(model.Chats, c => c.Id == "other");
        var saved = navigation.Get(Scope(model));
        Assert.DoesNotContain("other", saved.Pins);
        Assert.DoesNotContain("other", saved.Recents);
    }

    [Theory]
    [InlineData("error")]
    [InlineData("empty")]
    public async Task FailedOrEmptyInventoryNeverPrunes(string mode)
    {
        var session = new Session();
        var navigation = new ChatNavigation(Path.Combine(directory, "nav.json"));
        var model = await Load(session, navigation);
        var other = model.Chats.Single(c => c.Id == "other");
        model.OpenChat(other);
        model.TogglePin(other);
        await model.HistoryLoaded;
        var status = model.Status;

        if (mode == "error") session.ListError = new RpcException(new(StatusCode.Unavailable, "fixture"));
        else session.Empty = true;
        await model.RefreshMetadataAsync();

        var saved = navigation.Get(Scope(model));
        Assert.Contains("other", saved.Pins);
        Assert.Contains("other", saved.Recents);
        Assert.Equal(status, model.Status);
        if (mode == "error") Assert.Contains(model.Chats, c => c.Id == "other");
    }

    [Fact]
    public async Task InitialLoadPrunesOnlyIdsMissingFromCompleteInventory()
    {
        var path = Path.Combine(directory, "nav.json");
        var navigation = new ChatNavigation(path);
        var probe = new WorkspaceViewModel();
        await probe.ConfigureNavigationAsync("agent", navigation);
        var scope = Scope(probe);
        navigation.SetPinned(scope, "gone", true);
        navigation.SetPinned(scope, "other", true);
        navigation.RecordExplicitOpen(scope, "gone");

        var model = new WorkspaceViewModel();
        await model.ConfigureNavigationAsync("agent", navigation);
        await model.LoadAsync(new Session(), "local", default);
        var saved = navigation.Get(scope);
        Assert.Equal(["other"], saved.Pins);
        Assert.Empty(saved.Recents);
    }

    [Fact]
    public async Task StaleListResponseCannotRevertNewerSingleChatRead()
    {
        var session = new Session();
        var (model, gates) = await LoadWithGatedDelays(session);
        await Send(model);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.ListGate = gate.Task;
        var refresh = model.RefreshMetadataAsync(); // list snapshot taken with the old title
        session.Titles["mine"] = "Generated title";
        await Release(gates, 0);
        Assert.Equal("Generated title", Label(model, "mine"));
        session.ListTitleOverride = "Owner chat"; // the list was served before the generated title
        gate.SetResult();
        await refresh;
        Assert.Equal("Generated title", Label(model, "mine"));
    }

    private static readonly DateTimeOffset FirstActivity = DateTimeOffset.FromUnixTimeSeconds(1_710_000_000);

    [Fact]
    public async Task ActivityOnlyListRefreshNotifiesWithoutReloadAndNeverRegresses()
    {
        var session = new Session { ListedActivity = FirstActivity };
        var model = await Load(session);
        var load = model.HistoryLoaded;
        var changes = new List<string?>();
        model.PropertyChanged += (_, args) => changes.Add(args.PropertyName);
        var newer = FirstActivity.AddMinutes(1);
        session.ListedActivity = newer;
        await model.RefreshMetadataAsync();
        Assert.Contains(nameof(model.Selected), changes);
        Assert.Contains(nameof(model.Chats), changes);
        Assert.Contains(nameof(model.Sidebar), changes);
        Assert.Equal(newer, model.Selected!.LastActivity);
        Assert.Same(load, model.HistoryLoaded);

        changes.Clear();
        session.ListedActivity = FirstActivity;
        await model.RefreshMetadataAsync();
        session.ListedActivity = null;
        await model.RefreshMetadataAsync();
        Assert.Equal(newer, model.Chats.Single(c => c.Id == "mine").LastActivity);
        Assert.DoesNotContain(nameof(model.Chats), changes);
    }

    [Fact]
    public async Task OpeningAndRenamingDoNotTouchActivity()
    {
        var session = new Session { ListedActivity = FirstActivity };
        var model = await Load(session);
        var chat = model.Chats.Single(c => c.Id == "other");
        model.OpenChat(chat);
        await model.HistoryLoaded;
        Assert.Equal(FirstActivity, model.Selected!.LastActivity);
        Assert.True(await model.RenameAsync(model.Selected, "Renamed"));
        Assert.Equal(FirstActivity, model.Selected!.LastActivity);
        Assert.Equal(FirstActivity, model.Chats.Single(c => c.Id == "other").LastActivity);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DispatchStampsExistingOrNewChatBeforeRecapAndRejectsStaleSnapshots(bool existing)
    {
        var session = new Session { PinnedConversation = existing ? "mine" : null, ListedActivity = FirstActivity };
        var model = await Load(session);
        var sentAt = FirstActivity.AddMinutes(2);
        model.TurnClock = () => sentAt.ToOffset(TimeSpan.FromHours(3));
        var listGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.ListGate = listGate.Task;
        var staleList = model.RefreshMetadataAsync();
        var turnGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.TurnGate = turnGate.Task;
        session.ReadActivity = FirstActivity;

        var sending = Send(model);
        var id = model.Selected!.Id;
        Assert.Equal(sentAt, model.Selected.LastActivity);
        Assert.Equal(TimeSpan.Zero, model.Selected.LastActivity?.Offset);
        listGate.SetResult();
        await staleList;
        turnGate.SetResult();
        await sending;
        Assert.Equal(sentAt, model.Chats.Single(c => c.Id == id).LastActivity);
        Assert.Equal(sentAt, model.Selected!.LastActivity);
    }

    [Fact]
    public async Task DateOnlyRecapReadAppliesAndSurvivesInFlightList()
    {
        var session = new Session { ListedActivity = FirstActivity };
        var (model, gates) = await LoadWithGatedDelays(session);
        model.TurnClock = () => FirstActivity;
        await Send(model); // populate the recap; the follow-up changes only activity
        var load = model.HistoryLoaded;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.ListGate = gate.Task;
        var staleList = model.RefreshMetadataAsync();
        var newer = FirstActivity.AddMinutes(1);
        session.ReadActivity = newer;
        await Release(gates, 0);
        Assert.Equal(newer, model.Selected!.LastActivity);
        Assert.Same(load, model.HistoryLoaded);
        gate.SetResult();
        await staleList;
        Assert.Equal(newer, model.Chats.Single(c => c.Id == "mine").LastActivity);
    }

    private static string Scope(WorkspaceViewModel model) =>
        (string)typeof(WorkspaceViewModel).GetField("scope", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(model)!;

    private static string Label(WorkspaceViewModel model, string id) => model.Chats.Single(c => c.Id == id).Title;

    private static async Task<WorkspaceViewModel> Load(Session session, ChatNavigation? navigation = null)
    {
        var model = new WorkspaceViewModel { LateTitleDelays = [] };
        if (navigation != null) await model.ConfigureNavigationAsync("agent", navigation);
        await model.LoadAsync(session, "local", default);
        await model.HistoryLoaded;
        return model;
    }

    private static async Task<(WorkspaceViewModel, List<TaskCompletionSource>)> LoadWithGatedDelays(Session session)
    {
        var gates = new List<TaskCompletionSource>();
        var model = new WorkspaceViewModel
        {
            LateTitleDelays = [TimeSpan.FromSeconds(15)],
            MetadataDelay = (_, _) =>
            {
                var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                gates.Add(gate);
                return gate.Task;
            }
        };
        await model.LoadAsync(session, "local", default);
        await model.HistoryLoaded;
        return (model, gates);
    }

    private static async Task Release(List<TaskCompletionSource> gates, int index)
    {
        Assert.True(gates.Count > index, "late title read was not scheduled");
        gates[index].SetResult();
        for (var i = 0; i < 20; i++) await Task.Delay(10);
    }

    private static Task Send(WorkspaceViewModel model)
    {
        model.Draft = "Message";
        return model.Send().WaitAsync(TimeSpan.FromSeconds(3));
    }

    private sealed class Session : IAgentSession, ITurnSession, IChatRefreshSession, IChatRenameSession
    {
        public Dictionary<string, string> Titles { get; } = new() { ["mine"] = "Owner chat", ["other"] = "Other chat" };
        public HashSet<string> Hidden { get; } = [];
        public Dictionary<string, int> HistoryReads { get; } = new();
        public IReadOnlyList<ChatSummary> Extra { get; set; } = [];
        public Task ListGate { get; set; } = Task.CompletedTask;
        public Exception? ListError { get; set; }
        public bool Empty { get; set; }
        public string? ListTitleOverride { get; set; }
        public Task<bool> RenameResult { get; set; } = Task.FromResult(true);
        public int Reads, Lists;
        public string? PinnedConversation { get; init; } = "mine";
        public DateTimeOffset? ListedActivity { get; set; }
        public DateTimeOffset? ReadActivity { get; set; }
        public Task TurnGate { get; set; } = Task.CompletedTask;

        public Task<ChatRefresh?> ReadChatAsync(string id, CancellationToken token)
        {
            Reads++;
            return Task.FromResult<ChatRefresh?>(new("Recap", Titles.GetValueOrDefault(id, "Message"), ReadActivity));
        }

        public async Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token)
        {
            Lists++;
            var snapshot = new Dictionary<string, string>(Titles);
            var activity = ListedActivity;
            await ListGate;
            if (ListError != null) throw ListError;
            if (Empty) return [];
            return [..Extra, ..snapshot.Where(t => !Hidden.Contains(t.Key))
                .Select(t => new ChatSummary(t.Key, ListTitleOverride != null && t.Key == "mine" ? ListTitleOverride : t.Value, "", "", activity))];
        }

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            HistoryReads[id] = HistoryReads.GetValueOrDefault(id) + 1;
            await Task.CompletedTask;
            yield break;
        }

        public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            [EnumeratorCancellation] CancellationToken token)
        {
            await TurnGate;
            yield return new() { FinalResponse = new() { Output = "Reply" } };
        }

        public Task<bool> RenameAsync(string id, string title, CancellationToken token) => RenameResult;
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
