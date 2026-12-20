using Grpc.Core;
using System.Runtime.CompilerServices;
using Xunit;

namespace Cercano.Desktop.Tests;

public sealed class ChatRecapTests
{
    [Fact]
    public async Task CompletedTurnUpdatesBothSurfacesWithoutReloadingOrOverwritingEdits()
    {
        using var session = new Session();
        var model = await LoadAsync(session);
        Assert.Equal("Initial recap", model.Recap);
        Assert.Equal("Initial recap", RecapEntry(model, "mine").Recap);
        Assert.False(RecapEntry(model, "other").HasRecap);
        Assert.DoesNotContain(model.Sidebar, entry => entry.Header && entry.HasRecap);

        var rows = model.Transcript;
        var load = model.HistoryLoaded;
        var send = Send(model);
        Assert.Equal("mine", Assert.Single(session.Reads).Id);
        Assert.False(model.CanStop);
        model.Draft = "Next draft";
        Assert.True(await model.RenameAsync(model.Selected!, "Edited title"));
        var changes = new List<string?>();
        model.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        session.Reads[0].Result.SetResult("Refreshed recap");
        await send;

        Assert.Equal("Edited title", model.Title);
        Assert.Equal("Next draft", model.Draft);
        Assert.Same(rows, model.Transcript);
        Assert.Same(load, model.HistoryLoaded);
        Assert.Equal("Refreshed recap", model.Recap);
        Assert.True(model.HasRecap);
        Assert.Equal("Refreshed recap", RecapEntry(model, "mine").Recap);
        Assert.Contains(nameof(model.Recap), changes);
        Assert.Contains(nameof(model.Sidebar), changes);
    }

    [Fact]
    public async Task FirstCompletedTurnRefreshesNewlyOwnedChat()
    {
        using var session = new Session { PinnedConversation = null };
        var model = await LoadAsync(session);
        Assert.Null(model.Selected);
        var send = Send(model);
        var chat = Assert.IsType<ChatSummary>(model.Selected);
        var read = Assert.Single(session.Reads);
        Assert.Equal(chat.Id, read.Id);
        Assert.False(model.HasRecap);
        read.Result.SetResult("First recap");
        await send;
        Assert.Equal("First recap", model.Recap);
        Assert.Equal("First recap", RecapEntry(model, chat.Id).Recap);
    }

    [Fact]
    public async Task SwitchedChatKeepsItsOwnRecapAndMatchingEmptyResponseClearsOwnerRecap()
    {
        using var session = new Session();
        var model = await LoadAsync(session);
        var send = Send(model);
        var oldOwner = RecapEntry(model, "mine");
        RecapEntry(model, "other").Open();
        await model.HistoryLoaded;
        Assert.Null(model.Recap);
        Assert.False(model.HasRecap);
        model.Draft = "Saved chat draft";

        session.Reads[0].Result.SetResult("");
        await send;
        Assert.Equal("other", model.Selected?.Id);
        Assert.Equal("Saved chat draft", model.Draft);
        Assert.Null(model.Recap);
        Assert.False(RecapEntry(model, "mine").HasRecap);
        oldOwner.Open();
        await model.HistoryLoaded;
        Assert.False(model.HasRecap);
    }

    [Fact]
    public async Task OlderResponseCannotReplaceNewerTurnRecap()
    {
        using var session = new Session();
        var model = await LoadAsync(session);
        var first = Send(model);
        var second = Send(model);
        Assert.Equal(2, session.Reads.Count);
        session.Reads[1].Result.SetResult("Newest recap");
        await second;
        session.Reads[0].Result.SetResult("Stale recap");
        await first;
        Assert.Equal("Newest recap", model.Recap);
        Assert.Equal("Newest recap", RecapEntry(model, "mine").Recap);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReloadOrCancellationDiscardsPendingResponse(bool cancel)
    {
        using var session = new Session();
        using var lifetime = new CancellationTokenSource();
        var model = await LoadAsync(session, lifetime.Token);
        var send = Send(model);
        if (cancel) lifetime.Cancel();
        else
        {
            session.InitialRecap = "Reloaded recap";
            await model.LoadAsync(session, "local", lifetime.Token);
            await model.HistoryLoaded;
        }
        session.Reads[0].Result.SetResult("Stale recap");
        await send;
        Assert.Equal(session.InitialRecap, model.Recap);
        Assert.Equal(session.InitialRecap, RecapEntry(model, "mine").Recap);
    }

    [Fact]
    public async Task FailedRecapReadKeepsLastKnownRecapAndDoesNotInterruptTurn()
    {
        using var session = new Session();
        var model = await LoadAsync(session);
        var status = model.Status;
        var send = Send(model);
        session.Reads[0].Result.SetException(new RpcException(new(StatusCode.Unavailable, "fixture")));
        await send;
        Assert.Equal("Initial recap", model.Recap);
        Assert.Equal(status, model.Status);
        Assert.False(model.CanCheckHistory);
    }

    private static async Task<WorkspaceViewModel> LoadAsync(Session session, CancellationToken token = default)
    {
        var model = new WorkspaceViewModel();
        await model.LoadAsync(session, "local", token);
        await model.HistoryLoaded;
        return model;
    }

    private static Task Send(WorkspaceViewModel model)
    {
        model.Draft = "Message";
        return model.Send().WaitAsync(TimeSpan.FromSeconds(3));
    }

    private static SidebarEntry RecapEntry(WorkspaceViewModel model, string id) =>
        model.Sidebar.First(entry => entry.Chat?.Id == id);

    private sealed class Session : IAgentSession, ITurnSession, IChatRecapSession, IChatRenameSession
    {
        public string? PinnedConversation { get; init; } = "mine";
        public string InitialRecap { get; set; } = "Initial recap";
        public List<(string Id, TaskCompletionSource<string?> Result)> Reads { get; } = [];

        public Task<string?> ReadRecapAsync(string id, CancellationToken token)
        {
            // Ignore cancellation so the tests exercise the workspace's response guard.
            var result = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Reads.Add((id, result));
            return result.Task;
        }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("mine", "Owner chat", "", InitialRecap), new("other", "Other chat", "", "  ")]);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.CompletedTask;
            yield break;
        }

        public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.CompletedTask;
            yield return new() { FinalResponse = new() { Output = "Reply" } };
        }

        public Task<bool> RenameAsync(string id, string title, CancellationToken token) => Task.FromResult(true);
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
