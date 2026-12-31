using System.Runtime.CompilerServices;
using Xunit;

namespace Cercano.Desktop.Tests;

public sealed class WorkspaceQueueTests
{
    [Fact]
    public async Task BusyDraftIsNotIgnored()
    {
        using var session = new Scripted();
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        vm.Draft = "one";
        var pending = vm.Send();
        Assert.True(vm.CanStop);
        vm.Draft = "two";
        await vm.Submit();
        session.Finish(0);
        await session.Started(2);
        Assert.Equal(["one", "two"], session.Texts);
    }

    private static List<TranscriptRow> Rows(WorkspaceViewModel vm) =>
        Enumerable.Range(0, vm.Transcript.Count).Select(i => vm.Transcript[i]).ToList();

    private static async Task Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 300 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }

    private static async Task<(Scripted Session, WorkspaceViewModel Vm, Task First)> Busy(Scripted? session = null)
    {
        session ??= new Scripted();
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        vm.Draft = "one";
        Assert.True(vm.CanSubmit);
        var first = vm.Submit();
        await session.Started(1);
        return (session, vm, first);
    }

    [Fact]
    public async Task QueueIsVisibleFifoAndDrainsOneAtATime()
    {
        var (session, vm, first) = await Busy();
        List<string?> changes = [];
        vm.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        Assert.False(vm.CanSend);
        Assert.False(vm.CanSubmit); // empty editor, nothing staged
        vm.Draft = "two";
        Assert.True(vm.CanSubmit);
        await vm.Submit();
        vm.Draft = "three";
        await vm.Submit();
        Assert.Contains(nameof(vm.QueuedPrompts), changes);
        Assert.Contains(nameof(vm.HasQueuedPrompts), changes);
        Assert.True(vm.HasQueuedPrompts);
        Assert.Equal(["two", "three"], vm.QueuedPrompts);
        Assert.Equal("", vm.Draft);
        Assert.Single(session.Texts);
        session.Finish(0);
        await session.Started(2);
        await Eventually(() => vm.QueuedPrompts.SequenceEqual(["three"]));
        Assert.True(vm.CanStop);
        session.Finish(1);
        await session.Started(3);
        session.Finish(2);
        await first.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(["one", "two", "three"], session.Texts);
        Assert.Equal(1, session.MaxRunning);
        Assert.False(vm.HasQueuedPrompts);
        Assert.False(vm.CanStop);
        Assert.Equal(3, Rows(vm).Count(r => r.Kind == TranscriptKind.User));
        Assert.DoesNotContain(Rows(vm), r => r.Kind == TranscriptKind.Warning);
    }

    [Fact]
    public async Task StopCancelsCurrentAndStartsNext()
    {
        var (session, vm, first) = await Busy();
        vm.Draft = "two";
        await vm.Submit();
        vm.Stop();
        await session.Started(2);
        Assert.True(session.Tokens[0].IsCancellationRequested);
        Assert.False(session.Tokens[1].IsCancellationRequested);
        Assert.False(vm.HasQueuedPrompts);
        Assert.Contains(Rows(vm), r => r.Text == "Stopped. Sending the next queued prompt.");
        session.Finish(1);
        await first.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(vm.CanCheckHistory);
        Assert.Equal(1, session.MaxRunning);
    }

    [Fact]
    public async Task StopWithoutQueueKeepsRecoveryGate()
    {
        var (session, vm, first) = await Busy();
        vm.Stop();
        await first.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(vm.CanCheckHistory);
        Assert.False(vm.CanSubmit);
        Assert.Single(session.Texts);
    }

    [Fact]
    public async Task EmptySubmitSteersSilently()
    {
        var (session, vm, first) = await Busy();
        vm.Draft = "two";
        await vm.Submit();
        Assert.True(vm.CanSubmit);
        await vm.Submit(); // empty editor
        await session.Started(2);
        Assert.True(session.Tokens[0].IsCancellationRequested);
        Assert.DoesNotContain(Rows(vm), r => r.Kind is TranscriptKind.Warning || r.Text.StartsWith("Stopped"));
        Assert.False(vm.CanSubmit); // nothing left to steer with
        session.Finish(1);
        await first.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(["one", "two"], session.Texts);
    }

    [Fact]
    public async Task TaskWaitOnlyTurnIsSteeredOnFirstSubmit()
    {
        var (session, vm, first) = await Busy(new Scripted { FirstTool = "task_wait" });
        await Eventually(() => Rows(vm).Any(r => r.Kind == TranscriptKind.Tool));
        vm.Draft = "two";
        await vm.Submit();
        await session.Started(2);
        Assert.True(session.Tokens[0].IsCancellationRequested);
        session.Finish(1);
        await first.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1, session.MaxRunning);
    }

    [Fact]
    public async Task OtherToolsKeepPromptQueued()
    {
        var (session, vm, first) = await Busy(new Scripted { FirstTool = "shell" });
        await Eventually(() => Rows(vm).Any(r => r.Kind == TranscriptKind.Tool));
        vm.Draft = "two";
        await vm.Submit();
        Assert.False(session.Tokens[0].IsCancellationRequested);
        Assert.Equal(["two"], vm.QueuedPrompts);
        session.Finish(0);
        session.Finish(1);
        await first.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(["one", "two"], session.Texts);
    }

    [Fact]
    public async Task UnstageRestoresNewestOnlyIntoEmptyEditorWithImages()
    {
        var (session, vm, first) = await Busy();
        vm.Draft = "two";
        await vm.Submit();
        var marker = vm.RegisterImages([new SavedBlock("", "image/png", [1, 2, 3])]);
        vm.Draft = "look " + marker;
        Assert.True(vm.HasThumbnails);
        await vm.Submit();
        Assert.False(vm.HasThumbnails);
        vm.Draft = "typing";
        Assert.False(vm.TryUnstageLast());
        vm.Draft = "";
        Assert.True(vm.TryUnstageLast());
        Assert.Equal("look " + marker, vm.Draft);
        Assert.True(vm.HasThumbnails);
        Assert.Equal(["two"], vm.QueuedPrompts);
        await vm.Submit(); // re-stage with its image
        session.Finish(0);
        session.Finish(1);
        session.Finish(2);
        await first.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(["one", "two", "look " + marker], session.Texts);
        Assert.Equal([0, 0, 1], session.ImageCounts);
        vm.Draft = "";
        Assert.False(vm.TryUnstageLast());
    }

    [Fact]
    public async Task UnstagingMakesRoomByForgettingRemovedImages()
    {
        static SavedBlock Large() => new("", "image/png", new byte[20 << 20]);
        var (session, vm, first) = await Busy();
        var queued = vm.Draft = vm.RegisterImages([Large()])!;
        await vm.Submit();
        var removed = vm.Draft = vm.RegisterImages([Large()])!;
        vm.Draft = "";
        Assert.True(vm.TryUnstageLast());
        Assert.Equal(queued, vm.Draft);
        Assert.Single(vm.Thumbnails);
        vm.Draft = queued + removed;
        Assert.Equal(queued, Assert.Single(vm.Thumbnails).Marker);
        vm.Draft = "";
        session.Finish(0);
        await first.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task QueuesAndDraftsStayPerChat()
    {
        var (session, vm, first) = await Busy();
        var chat = vm.Selected!;
        vm.Draft = "two";
        await vm.Submit();
        vm.NewChat();
        Assert.Null(vm.Selected);
        Assert.False(vm.HasQueuedPrompts);
        Assert.Empty(vm.QueuedPrompts);
        vm.Draft = "elsewhere";
        Assert.False(vm.TryUnstageLast());
        vm.Selected = chat;
        Assert.Equal(["two"], vm.QueuedPrompts);
        Assert.Equal("", vm.Draft);
        vm.NewChat();
        Assert.Equal("elsewhere", vm.Draft);
        session.Finish(0);
        await session.Started(2);
        Assert.Equal("elsewhere", vm.Draft);
        session.Finish(1);
        await first.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(["one", "two"], session.Texts);
    }

    [Fact]
    public async Task SlashCommandsAreNeverQueued()
    {
        var (session, vm, first) = await Busy();
        vm.Draft = "/config cloud-api-key dummy-value";
        Assert.False(vm.CanSubmit);
        await vm.Submit();
        Assert.False(vm.HasQueuedPrompts);
        Assert.Equal("/config cloud-api-key dummy-value", vm.Draft);
        session.Finish(0);
        await first.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Single(session.Texts);
    }

    [Fact]
    public async Task FailureHoldsQueueUntilHistoryIsChecked()
    {
        var (session, vm, first) = await Busy();
        vm.Draft = "two";
        await vm.Submit();
        session.Fail(0);
        await first.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Single(session.Texts);
        Assert.Equal(["two"], vm.QueuedPrompts);
        Assert.True(vm.CanCheckHistory);
        Assert.False(vm.CanSubmit);
        await vm.CheckHistory();
        Assert.False(vm.CanCheckHistory);
        Assert.True(vm.CanSubmit); // empty submit resumes the staged prompts
        var resumed = vm.Submit();
        await session.Started(2);
        Assert.False(vm.HasQueuedPrompts);
        session.Finish(1);
        await resumed.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(["one", "two"], session.Texts);
    }

    private sealed class Scripted : IAgentSession, IWorkspaceTurnSession
    {
        private readonly List<TaskCompletionSource> ends = [];
        private readonly List<TaskCompletionSource> starts = [];
        public List<string> Texts { get; } = [];
        public List<int> ImageCounts { get; } = [];
        public List<CancellationToken> Tokens { get; } = [];
        public int Running { get; private set; }
        public int MaxRunning { get; private set; }
        public string? PinnedConversation { get; init; }
        public string? FirstTool { get; set; }
        public bool Listed { get; init; }

        private TaskCompletionSource Slot(List<TaskCompletionSource> list, int index)
        {
            lock (list)
            {
                while (list.Count <= index) list.Add(new(TaskCreationOptions.RunContinuationsAsynchronously));
                return list[index];
            }
        }
        public void Finish(int index) => Slot(ends, index).TrySetResult();
        public void Fail(int index) => Slot(ends, index).TrySetException(new IOException());
        public Task Started(int count) => Slot(starts, count - 1).Task.WaitAsync(TimeSpan.FromSeconds(3));

        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            IReadOnlyList<Agent.InlineImage> images, string devWorkDir, CancellationToken token) => Run(text, images, token);
        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            IReadOnlyList<Agent.InlineImage> images, CancellationToken token) => Run(text, images, token);
        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token) =>
            Run(text, [], token);

        private async IAsyncEnumerable<Agent.StreamProcessResponse> Run(string text, IReadOnlyList<Agent.InlineImage> images,
            [EnumeratorCancellation] CancellationToken token)
        {
            var index = Texts.Count;
            Texts.Add(text);
            ImageCounts.Add(images.Count);
            Tokens.Add(token);
            Running++;
            MaxRunning = Math.Max(MaxRunning, Running);
            try
            {
                Slot(starts, index).TrySetResult();
                yield return new() { TokenDelta = new() { Content = "partial " + text } };
                if (index == 0 && FirstTool is { } tool)
                    yield return new() { ToolUseStart = new() { ToolUseId = "t1", ToolName = tool } };
                await Slot(ends, index).Task.WaitAsync(token);
                yield return new() { FinalResponse = new() { Output = "partial " + text } };
            }
            finally { Running--; }
        }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ChatSummary>>(
            PinnedConversation == null ? [] : Listed ? [new("mine", "Own", "", ""), new("other", "Other", "", "")] : []);
        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield break;
        }
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
