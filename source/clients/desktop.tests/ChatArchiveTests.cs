using System.Runtime.CompilerServices;
using Grpc.Core;
using Xunit;

namespace Cercano.Desktop.Tests;

public sealed class ChatArchiveTests
{
    [Fact]
    public async Task ConfirmationUpdatesCopiesWithoutResettingDraftSelectionPinOrActivity()
    {
        var directory = Directory.CreateTempSubdirectory("archive-navigation-fixture-");
        try
        {
            using var session = new Session();
            var vm = new WorkspaceViewModel();
            await vm.ConfigureNavigationAsync("fixture", new ChatNavigation(Path.Combine(directory.FullName, "nav.json")));
            await Load(session, vm);
            var original = vm.Selected!;
            vm.TogglePin(original);
            vm.Draft = "unsent";
            var transcript = vm.Transcript;
            var notifications = new List<string?>();
            vm.PropertyChanged += (_, e) => notifications.Add(e.PropertyName);
            var pending = vm.SetChatArchivedAsync(original, true);
            Assert.Same(original, vm.Selected);
            Assert.False(vm.Chats.Single().Archived);
            Assert.False(await vm.SetChatArchivedAsync(original, false));
            Assert.Contains("in progress", vm.Status);
            session.Mutation.SetResult(true);
            Assert.True(await pending);

            var archived = Assert.Single(vm.Chats);
            Assert.Equal(original with { Archived = true }, archived);
            Assert.Same(archived, vm.Selected);
            Assert.Same(transcript, vm.Transcript);
            Assert.Equal("unsent", vm.Draft);
            Assert.Contains(nameof(vm.Chats), notifications);
            Assert.Contains(nameof(vm.Sidebar), notifications);
            Assert.Contains(nameof(vm.Selected), notifications);
            Assert.Equal((original.Id, true), Assert.Single(session.Mutations));
            Assert.True(await vm.SetChatArchivedAsync(archived, false));
            Assert.Contains(vm.Sidebar, row => row.Chat?.Id == original.Id && row.Pinned);
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InFlightListDoesNotUndoConfirmationButLaterListCanRestore(bool startDuringMutation)
    {
        using var session = new Session();
        var vm = await Load(session);
        var stale = vm.Selected!;
        var list = Gate<IReadOnlyList<ChatSummary>>();
        session.List = () => list.Task;
        var refresh = startDuringMutation ? null : vm.RefreshMetadataAsync();
        var mutation = vm.SetChatArchivedAsync(stale, true);
        refresh ??= vm.RefreshMetadataAsync();
        session.Mutation.SetResult(true);
        Assert.True(await mutation);
        list.SetResult([stale with { Title = "Refreshed title" }]);
        await refresh;
        Assert.True(vm.Selected!.Archived);
        Assert.Equal("Refreshed title", vm.Selected.Title);
        session.List = () => Task.FromResult<IReadOnlyList<ChatSummary>>([stale]);
        await vm.RefreshMetadataAsync();
        Assert.False(vm.Selected.Archived);
    }

    [Fact]
    public async Task DelayedGetMergesLatestRecapAndActivityWithoutUndoingArchive()
    {
        using var session = new Session();
        var vm = await Load(session);
        vm.Draft = "message";
        var send = vm.Send().WaitAsync(TimeSpan.FromSeconds(5));
        await session.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var mutation = vm.SetChatArchivedAsync(vm.Selected!, true);
        session.Mutation.SetResult(true);
        Assert.True(await mutation);
        var activity = DateTimeOffset.UtcNow.AddMinutes(1);
        session.Read.SetResult(new("New recap", "New title", activity, Archived: false));
        await send;
        Assert.Equal(new("mine", "New title", "project", "New recap", activity, true), vm.Selected);
    }

    [Theory]
    [InlineData("rejected")]
    [InlineData("rpc")]
    [InlineData("replaced")]
    public async Task FailureIsVisibleAndDoesNotFlipFlag(string failure)
    {
        using var session = new Session();
        var vm = await Load(session);
        var mutation = vm.SetChatArchivedAsync(vm.Selected!, true);
        using var replacement = new Session();
        if (failure == "replaced") await Load(replacement, vm);
        if (failure == "rpc") session.Mutation.SetException(new RpcException(new(StatusCode.Unavailable, "private fixture detail")));
        else session.Mutation.SetResult(failure == "replaced");
        Assert.False(await mutation);
        Assert.False(vm.Chats.Single().Archived);
        Assert.Contains(failure == "replaced" ? "connection changed" : "Could not confirm", vm.Status);
        Assert.DoesNotContain("private fixture detail", vm.Status);
    }

    private static async Task<WorkspaceViewModel> Load(Session session, WorkspaceViewModel? vm = null)
    {
        vm ??= new();
        vm.LateTitleDelays = [];
        await vm.LoadAsync(session, "fixture", default);
        await vm.HistoryLoaded;
        return vm;
    }

    private static TaskCompletionSource<T> Gate<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Session : IAgentSession, ITurnSession, IChatArchiveSession, IChatRefreshSession
    {
        public string PinnedConversation => "mine";
        internal readonly List<(string, bool)> Mutations = [];
        internal readonly TaskCompletionSource<bool> Mutation = Gate<bool>();
        internal readonly TaskCompletionSource<bool> ReadStarted = Gate<bool>();
        internal readonly TaskCompletionSource<ChatRefresh?> Read = Gate<ChatRefresh?>();
        internal Func<Task<IReadOnlyList<ChatSummary>>> List = () => Task.FromResult<IReadOnlyList<ChatSummary>>(
            [new("mine", "Original", "project", "Old recap", DateTimeOffset.UnixEpoch)]);
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => List();
        public Task<bool> SetChatArchivedAsync(string id, bool archived, CancellationToken token)
        {
            Mutations.Add((id, archived));
            return Mutation.Task;
        }
        public Task<ChatRefresh?> ReadChatAsync(string id, CancellationToken token)
        {
            ReadStarted.SetResult(true);
            return Read.Task;
        }
        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.CompletedTask;
            yield break;
        }
        public async IAsyncEnumerable<global::Agent.StreamProcessResponse> SendAsync(string id, string text,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.CompletedTask;
            yield return new() { FinalResponse = new() { Output = "reply" } };
        }
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
