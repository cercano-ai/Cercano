using System.Diagnostics;
using System.Runtime.CompilerServices;
using Xunit;
using Grpc.Core;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

public sealed class ToolDetailWorkspaceTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);

    [Fact]
    public void LiveToolRowsCarryTheToolUseIdThroughCompletion()
    {
        var rows = new TranscriptRows();
        var turn = new TurnOutput(rows);
        turn.Apply(new() { ToolUseStart = new() { ToolUseId = "call-2", ToolName = "read" } });
        Assert.Equal("call-2", rows[0].ToolUseId);
        Assert.Equal(TranscriptKind.Tool, rows[0].Kind);
        turn.Apply(new() { ToolExecComplete = new() { ToolUseId = "call-2", Detail = "3 lines" } });
        Assert.Equal("call-2", rows[0].ToolUseId);
        Assert.Equal("read: 3 lines", rows[0].Text);
    }

    [Fact]
    public async Task HistoryToolTurnFetchesDetailOnceAndCachesAcrossCollapses()
    {
        using var session = new DetailSession(
            new HistoryPage(false, [ToolTurn("t1", "read: 3 lines", "call-1")])) { Hang = true };
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default).WaitAsync(WaitLimit);
        await vm.HistoryLoaded.WaitAsync(WaitLimit);

        var row = SingleRow(vm.Transcript);
        Assert.Equal(TranscriptKind.Tool, row.Kind);
        Assert.Equal("call-1", row.ToolUseId);
        Assert.Equal("read: 3 lines", row.Text);

        Toggle(row, true);
        Assert.True(row.Expanded);
        Assert.False(row.HasDetail);
        Assert.Equal("read: 3 lines", row.Text); // summary while the fetch is in flight
        Assert.Equal(1, session.Calls);
        Assert.Equal("tool", session.LastChat);
        Assert.Equal("call-1", session.LastToolUseId);

        session.Release.SetResult();
        await WaitUntil(() => row.HasDetail);
        Assert.Equal(DefaultDetail.ArgsJson, row.DetailArgs);
        Assert.Equal(DefaultDetail.Result, row.DetailResult);
        Assert.Equal($"{DefaultDetail.ArgsJson}\n{DefaultDetail.Result}", row.Text);

        // Collapse: back to the summary without refetching.
        Toggle(row, false);
        Assert.False(row.Expanded);
        Assert.Equal("read: 3 lines", row.Text);

        // Expand again: cached, no refetch.
        Toggle(row, true);
        Assert.True(row.Expanded);
        Assert.Equal(1, session.Calls);
        Assert.Contains("line one", row.Text);
    }

    [Fact]
    public async Task AssistantHistoryTurnProjectsEachToolUseAsAnExpandableCall()
    {
        using var session = new DetailSession(
            new HistoryPage(false, [
                new Wire.PersistedTurn
                {
                    Id = "a1", Role = "assistant", Content = "Ran two tools",
                    ContentJson = """[{"type":"text","text":"Ran two tools"},{"type":"tool_use","id":"call-9","name":"ls","input":{}},{"type":"tool_use","id":"call-10","name":"cd","input":{}}]"""
                }
            ]));
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default).WaitAsync(WaitLimit);
        await vm.HistoryLoaded.WaitAsync(WaitLimit);

        Assert.Equal(3, vm.Transcript.Count);
        var prose = vm.Transcript[0];
        Assert.Equal(TranscriptKind.Assistant, prose.Kind);
        Assert.Equal("Ran two tools", prose.Text);
        Assert.Null(prose.ToolUseId);
        Assert.Equal(new[] { ("call-9", "ls"), ("call-10", "cd") },
            new[] { vm.Transcript[1], vm.Transcript[2] }.Select(r => (r.ToolUseId!, r.Text)));
        Assert.All(new[] { vm.Transcript[1], vm.Transcript[2] }, r =>
        {
            Assert.Equal(TranscriptKind.Tool, r.Kind);
            Assert.NotNull(r.ToggleDetail);
            Assert.Null(r.Duration);
        });

        // Expanding a projected call fetches its own id, scoped to this chat.
        Toggle(vm.Transcript[2], true);
        await WaitUntil(() => vm.Transcript[2].HasDetail);
        Assert.Equal("call-10", session.LastToolUseId);
        Assert.Equal("tool", session.LastChat);
    }

    [Fact]
    public async Task MalformedContentJsonLeavesToolUseIdNull()
    {
        using var session = new DetailSession(
            new HistoryPage(false, [
                new Wire.PersistedTurn { Id = "bad", Role = "tool", Content = "broken", ContentJson = "{\"oops\":" },
                new Wire.PersistedTurn { Id = "noid", Role = "assistant", Content = "no id here",
                    ContentJson = """[{"type":"tool_use","name":"ls","input":{}}]""" },
                new Wire.PersistedTurn { Id = "plain", Role = "tool", Content = "no json" }
            ]));
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default).WaitAsync(WaitLimit);
        await vm.HistoryLoaded.WaitAsync(WaitLimit);

        Assert.Equal(3, vm.Transcript.Count);
        Assert.All(Enumerable.Range(0, 3).Select(i => vm.Transcript[i]), row => Assert.Null(row.ToolUseId));
        Assert.All(Enumerable.Range(0, 3).Select(i => vm.Transcript[i]), row => Assert.Null(row.ToggleDetail));
    }

    [Fact]
    public async Task SecondExpandWhileFetchIsInFlightDoesNotCallTwice()
    {
        using var session = new DetailSession(
            new HistoryPage(false, [ToolTurn("t1", "read: 3 lines", "call-1")])) { Hang = true };
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default).WaitAsync(WaitLimit);
        await vm.HistoryLoaded.WaitAsync(WaitLimit);

        var row = SingleRow(vm.Transcript);
        Toggle(row, true);
        Toggle(row, true);
        Assert.Equal(1, session.Calls);

        session.Release.SetResult();
        await WaitUntil(() => row.HasDetail);
        Assert.Equal(1, session.Calls);
    }

    [Fact]
    public async Task NullDetailShowsPlaceholderAndErrorResultIsPrefixed()
    {
        using var session = new DetailSession(
            new HistoryPage(false, [ToolTurn("t1", "read: gone", "call-null"),
                ToolTurn("t2", "search: boom", "call-err")]))
        { Script = id => id == "call-err" ? new ToolCallDetail("search", "{}", "boom", true, 0) : null };
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default).WaitAsync(WaitLimit);
        await vm.HistoryLoaded.WaitAsync(WaitLimit);

        var empty = vm.Transcript[0];
        Toggle(empty, true);
        await WaitUntil(() => empty.HasDetail);
        Assert.Equal("(no details)", empty.Text);
        Assert.Equal(1, session.Calls);

        var failing = vm.Transcript[1];
        Toggle(failing, true);
        await WaitUntil(() => failing.HasDetail);
        Assert.Contains("Error: boom", failing.Text);
    }

    [Fact]
    public async Task MissingDetailDoesNotClearFailureReportedWhileLookupWasInFlight()
    {
        using var session = new DetailSession(new HistoryPage(false, [])) { Hang = true, Script = _ => null };
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default).WaitAsync(WaitLimit);
        await vm.HistoryLoaded.WaitAsync(WaitLimit);

        var turn = new TurnOutput(vm.Transcript);
        turn.Apply(new() { ToolUseStart = new() { ToolUseId = "call-1", ToolName = "read" } });
        var row = SingleRow(vm.Transcript);
        vm.RequestToolDetail(row, true);
        Assert.Equal(1, session.Calls);
        turn.Apply(new() { ToolExecComplete = new() { ToolUseId = "call-1", IsError = true } });
        session.Release.SetResult();
        await WaitUntil(() => row.HasDetail);
        Assert.True(row.DetailIsError);
        Assert.StartsWith("failed", TranscriptPresentation.Status(row));
    }

    [Fact]
    public async Task RpcFailureCollapsesRowAndShowsFixedStatusWithoutAgentText()
    {
        using var session = new DetailSession(
            new HistoryPage(false, [ToolTurn("t1", "read: 3 lines", "call-1")]))
        {
            Script = _ => new ToolCallDetail("read", "{\"path\":\"secret-detail\"}", "secret-detail", true, 0),
            Throw = new RpcException(new Status(StatusCode.Unavailable, "secret-detail"))
        };
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default).WaitAsync(WaitLimit);
        await vm.HistoryLoaded.WaitAsync(WaitLimit);

        var row = SingleRow(vm.Transcript);
        Toggle(row, true);
        await WaitUntil(() => !row.Expanded && vm.Status == "Tool detail is not available.");
        Assert.False(row.HasDetail);
        Assert.Equal("read: 3 lines", row.Text);
        Assert.DoesNotContain("secret-detail", vm.Status);
        Assert.DoesNotContain("secret-detail", row.Text);
    }

    [Fact]
    public async Task UnownedChatNeverFetchesToolDetail()
    {
        using var session = new UnownedDetailSession(
            new HistoryPage(false, [ToolTurn("t1", "read: 3 lines", "call-1")]));
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default).WaitAsync(WaitLimit);
        vm.Selected = new ChatSummary("saved", "saved", "", "");
        await vm.HistoryLoaded.WaitAsync(WaitLimit);

        var row = SingleRow(vm.Transcript);
        Assert.Equal("call-1", row.ToolUseId);
        vm.RequestToolDetail(row, true);
        Assert.False(row.Expanded);
        Assert.False(row.HasDetail);
        Assert.Equal("Not sent. Tool detail needs your own chat.", vm.Status);
        Assert.Equal(0, session.Calls);
    }

    [Fact]
    public async Task ViewerModeNeverFetchesToolDetail()
    {
        var vm = new WorkspaceViewModel();
        await vm.WatchAsync(new EmptyViewer(), default).WaitAsync(WaitLimit);
        var row = new TranscriptRow("x1", TranscriptKind.Tool, "read: 3 lines") { ToolUseId = "call-1" };
        vm.Transcript.Append(row);
        vm.RequestToolDetail(row, true);
        Assert.False(row.Expanded);
        Assert.False(row.HasDetail);
        Assert.Equal("Not sent. Tool detail needs your own chat.", vm.Status);
    }

    [Fact]
    public async Task LateResultForAnotherChatIsDropped()
    {
        using var session = new DetailSession(
            new HistoryPage(false, [ToolTurn("t1", "read: 3 lines", "call-1")])) { Hang = true };
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default).WaitAsync(WaitLimit);
        await vm.HistoryLoaded.WaitAsync(WaitLimit);

        var row = SingleRow(vm.Transcript);
        Toggle(row, true);
        Assert.Equal(1, session.Calls);

        vm.Selected = new ChatSummary("other", "Other", "", "");
        await vm.HistoryLoaded.WaitAsync(WaitLimit);
        var other = SingleRow(vm.Transcript);
        Assert.False(ReferenceEquals(row, other));

        session.Release.SetResult();
        await session.FetchDone.Task.WaitAsync(WaitLimit);
        Assert.False(row.HasDetail);
        var stillPresent = Enumerable.Range(0, vm.Transcript.Count).Any(i => ReferenceEquals(vm.Transcript[i], row));
        Assert.False(stillPresent);
        Assert.DoesNotContain("line one", other.Text);
        Assert.DoesNotContain("Tool detail", vm.Status);
    }

    private static void Toggle(TranscriptRow row, bool expand) => row.ToggleDetail?.Invoke(row, expand);

    private static TranscriptRow SingleRow(TranscriptRows rows)
    {
        Assert.Equal(1, rows.Count);
        return rows[0];
    }

    private static Wire.PersistedTurn ToolTurn(string id, string content, string toolUseId) => new()
    {
        Id = id, Role = "tool", Content = content,
        ContentJson = "[{\"type\":\"tool_use\",\"id\":\"" + toolUseId +
            "\",\"name\":\"read\",\"input\":{\"path\":\"a.txt\"}}]"
    };

    private static async Task WaitUntil(Func<bool> done, [CallerMemberName] string name = "")
    {
        var clock = Stopwatch.StartNew();
        while (!done())
        {
            if (clock.Elapsed > WaitLimit) throw new TimeoutException($"{name}: condition not met within {WaitLimit}");
            await Task.Delay(10);
        }
    }

    private static ToolCallDetail DefaultDetail => new("read", """{"path":"a.txt"}""", "line one", false, 0);

    private sealed class DetailSession(params HistoryPage[] pages)
        : IAgentSession, ITurnSession, IToolDetailSession
    {
        public Func<string, ToolCallDetail?> Script { get; init; } = _ => DefaultDetail;
        public Exception? Throw { get; init; }
        public bool Hang { get; init; }
        public int Calls { get; private set; }
        public string? LastChat { get; private set; }
        public string? LastToolUseId { get; private set; }
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FetchDone { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Dispose() { }
        public string? PinnedConversation => "tool";
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new ChatSummary("tool", "Tool chat", "", "")]);

        public IAsyncEnumerable<Wire.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token)
        {
            throw new NotSupportedException();
        }

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            foreach (var page in pages) yield return page;
        }

        public async Task<ToolCallDetail?> ReadToolCallAsync(string chat, string toolUseId, CancellationToken token)
        {
            Calls++;
            LastChat = chat;
            LastToolUseId = toolUseId;
            try
            {
                if (Throw != null) throw Throw;
                if (Hang) await Release.Task.WaitAsync(token);
                return Script(toolUseId);
            }
            finally
            {
                FetchDone.TrySetResult();
            }
        }
    }

    private sealed class UnownedDetailSession(params HistoryPage[] pages) : IAgentSession, IToolDetailSession
    {
        public int Calls { get; private set; }

        public void Dispose() { }
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new ChatSummary("other", "Other", "", "")]);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            if (id == "saved") foreach (var page in pages) yield return page;
        }

        public Task<ToolCallDetail?> ReadToolCallAsync(string chat, string toolUseId, CancellationToken token)
        {
            Calls++;
            throw new InvalidOperationException("fetch must never happen here");
        }
    }

    private sealed class EmptyViewer : IReplyViewer
    {
        public async IAsyncEnumerable<Wire.StreamProcessResponse> Replies([EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield break;
        }

        public Task<Wire.GetConversationTurnsResponse> Snapshot(CancellationToken token) => throw new NotSupportedException();
    }
}
