using System.Text.Json;
using Xunit;
using Feed = Cercano.Desktop.Tests.TaskTabLifecycleTests.Feed;

namespace Cercano.Desktop.Tests;

/// <summary>Task transcript parity with the main chat and the terminal
/// (cli/internal/ui/task_subscription.go applyTaskSubscription /
/// applyTaskDispatchStartCard). Fixtures use the exact JSON the server's
/// dispatchhistory.Recorder persists and SubscribeTasks replays verbatim.</summary>
public sealed class TaskTranscriptParityTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    // Values that must never reach a row unrequested: credentials in args, tool output, work_dir path, reasoning.
    internal static readonly string[] Secrets =
        ["sk-live-SECRET", "/Users/dev/secret-project", "FAIL secret_test.go", "private reasoning", "200000", "parent-private"];

    internal static string DispatchStart(string task = "Run the unit tests and report failures") => JsonSerializer.Serialize(new
    {
        mode = "agentic", task, work_dir = "/Users/dev/secret-project", parent_conversation_id = "parent-private",
        provider = "ollama", model = "qwen3:14b", tier = "medium", fallback_tier = "small", is_cloud = false,
        granted_tools = new[] { "terminal", "read_file" }, max_iterations = 40, token_budget = 200000,
        context_window = 32768, context_window_known = true
    });

    internal static string ModelResponse(string? text, params (string Id, string Name)[] calls)
    {
        var blocks = new List<object> { new { type = "reasoning", text = "private reasoning" } };
        if (text != null) blocks.Add(new { type = "text", text });
        foreach (var (id, name) in calls)
            blocks.Add(new { type = "tool_use", id, name, input = new { command = "go test --token=sk-live-SECRET" } });
        return JsonSerializer.Serialize(new
        {
            provider = "ollama", model = "qwen3:14b", stop_reason = calls.Length != 0 ? "tool_use" : "end_turn",
            input_tokens = 812, output_tokens = 64, blocks
        });
    }

    internal static string ToolCall(string id, string name) => JsonSerializer.Serialize(new
    {
        tool_use_id = id, tool_name = name, args = "{\"command\":\"go test ./... --token=sk-live-SECRET\"}"
    });

    internal static string ToolResult(string id, string name, bool error) => JsonSerializer.Serialize(new
    {
        tool_use_id = id, tool_name = name, content = "FAIL secret_test.go in /Users/dev/secret-project", is_error = error,
        truncated = false
    });

    internal static Agent.TaskSubscriptionEvent Progress(long seq, string kind, string payload, string task = "t",
        string child = "child") => new()
    {
        Progress = new() { TaskId = task, ChildId = child, Sequence = seq, Kind = kind, Iteration = 1, PayloadJson = payload }
    };

    internal static Agent.TaskSubscriptionEvent Snapshot(string status, string task = "t", string child = "child") => new()
    {
        Task = new() { TaskId = task, ChildId = child, ParentId = "parent", Status = status, Task = "Run the unit tests and report failures" }
    };

    internal static Agent.TaskSubscriptionEvent[] Producer() =>
    [
        Progress(1, "dispatch_start", DispatchStart()),
        Progress(2, "model_request", "{\"system\":\"parent-private\"}"), // excluded by the server; ignored if seen
        Progress(3, "model_response", ModelResponse("I'll run the tests first.", ("call_1", "terminal"), ("call_2", "read_file"))),
        Progress(4, "tool_call", ToolCall("call_1", "terminal")),
        Progress(5, "tool_call", ToolCall("call_2", "read_file")),
        Progress(6, "tool_result", ToolResult("call_1", "terminal", error: true)),
        Progress(7, "tool_result", ToolResult("call_2", "read_file", error: false)),
        Progress(8, "model_response", ModelResponse("Now the parser.", ("call_3", "mcp__fs__grep"))),
        Progress(9, "tool_call", ToolCall("call_3", "mcp__fs__grep")),
        Progress(10, "tool_result", ToolResult("call_3", "mcp__fs__grep", error: false)),
        Progress(11, "model_response", ModelResponse("One test fails in the parser.")),
        Progress(12, "dispatch_done", "{\"iterations\":3,\"called_tools\":[\"terminal\"]}"),
    ];

    private static IEnumerable<TranscriptRow> All(TranscriptRows rows) => Enumerable.Range(0, rows.Count).Select(i => rows[i]);

    internal static void AssertNoLeak(TranscriptRows rows)
    {
        foreach (var row in All(rows))
            foreach (var secret in Secrets)
            {
                Assert.DoesNotContain(secret, row.Text);
                Assert.DoesNotContain(secret, TranscriptPresentation.Describe(row));
            }
    }

    private static async Task<WorkspaceViewModel> OpenAsync(Feed feed)
    {
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(feed, "fake", feed.Lifetime);
        vm.Selected = vm.Chats.First(chat => chat.Id == "parent");
        await vm.HistoryLoaded;
        await feed.PublishAsync(new Agent.TaskSubscriptionEvent { SnapshotComplete = true });
        return vm;
    }

    private static async Task DisposeAsync(WorkspaceViewModel vm)
    {
        vm.Selected = null;
        await vm.TaskReader.WaitAsync(Timeout);
    }

    [Fact]
    public async Task ReplayedProducerShowsOneStructuredKickoffToolRowsAndProse()
    {
        using var feed = new Feed([Snapshot("running"), .. Producer()]);
        var vm = await OpenAsync(feed);
        var tab = Assert.Single(vm.TaskTabs);
        var rows = tab.Rows;

        // One kickoff, first, with assignment, route/provider, model, tier and granted tools.
        var kickoff = Assert.Single(All(rows), r => r.Id == "task");
        Assert.Same(kickoff, rows[0]);
        Assert.Equal(TranscriptKind.Info, kickoff.Kind);
        foreach (var expected in new[] { "Run the unit tests and report failures", "ollama", "qwen3:14b", "medium", "terminal", "read_file", "open" })
            Assert.Contains(expected, kickoff.Text);

        // No generic or empty progress summaries.
        foreach (var generic in new[] { "Task started.", "Model responded.", "Tool called.", "Tool completed.", "Tool failed.", "Tool result recorded.", "Task note recorded." })
            Assert.DoesNotContain(All(rows), r => r.Text == generic);
        Assert.DoesNotContain(All(rows), r => r.Text.Trim().Length == 0);

        // Genuine prose kept; tool events are Tool rows with safe names, correlated and finished.
        Assert.Equal(["I'll run the tests first.", "Now the parser.", "One test fails in the parser."],
            All(rows).Where(r => r.Kind == TranscriptKind.Assistant).Select(r => r.Text));
        var tools = All(rows).Where(r => r.Kind == TranscriptKind.Tool).ToArray();
        Assert.Equal(["Terminal · go test ./... …", "Read file", "Grep"],
            tools.Select(TranscriptPresentation.Describe));
        Assert.All(tools, t => Assert.False(t.IsStreaming));
        Assert.Equal([true, false, false], tools.Select(t => t.DetailIsError));
        Assert.Equal(["failed", "", ""], tools.Select(TranscriptPresentation.Status)); // replay: no made-up durations
        Assert.Equal(["call_1", "call_2", "call_3"], tools.Select(t => t.ToolUseId));
        Assert.All(tools, t => Assert.Equal("child", t.ChildConversation)); // never a parent-chat detail lookup
        AssertNoLeak(rows);

        // The failed call stays visible while its successful sibling folds under the summary.
        var display = rows.Display;
        var group = Enumerable.Range(0, display.Count).Select(i => display[i]).Single(r => r.IsToolGroup);
        Assert.Equal("2 tool calls (Terminal, Read_file)", group.Text);
        Assert.Equal("1 failed", TranscriptPresentation.Status(group));
        Assert.False(group.Expanded);
        Assert.False(group.ToolGroup!.Previewable);
        Assert.Equal(display.IndexFor(group) + 1, display.IndexFor(tools[0]));
        Assert.Equal(display.IndexFor(group), display.IndexFor(tools[1]));
        Assert.True(display.IndexFor(tools[2]) > display.IndexFor(tools[0]));
        vm.ToggleToolGroup(group);
        Assert.True(group.Expanded);
        Assert.Equal([tools[0], tools[1]], rows.ToolGroupMembers(group));
        vm.ToggleToolGroup(group);
        Assert.Same(tools[0], display[display.IndexFor(group) + 1]);
        await DisposeAsync(vm);
    }

    [Fact]
    public async Task LiveToolCallRunsThenCompletesWithObservedDuration()
    {
        using var feed = new Feed(Snapshot("running"));
        var vm = await OpenAsync(feed);
        var tab = Assert.Single(vm.TaskTabs);
        await feed.PublishAsync(Progress(1, "dispatch_start", DispatchStart()));
        await feed.PublishAsync(Progress(2, "model_response", ModelResponse("Running.", ("call_1", "terminal"))));
        await feed.PublishAsync(Progress(3, "tool_call", ToolCall("call_1", "terminal")));
        var tool = All(tab.Rows).Single(r => r.Kind == TranscriptKind.Tool);
        Assert.True(tool.IsStreaming);
        Assert.Equal("running…", TranscriptPresentation.Status(tool));
        await Task.Delay(15);
        await feed.PublishAsync(Progress(4, "tool_result", ToolResult("call_1", "terminal", error: false)));
        Assert.False(tool.IsStreaming);
        Assert.NotNull(tool.Duration); // client-observed between live call and result
        Assert.True(tool.Duration >= TimeSpan.FromMilliseconds(10));
        Assert.Equal(1, All(tab.Rows).Count(r => r.Kind == TranscriptKind.Tool));
        Assert.Single(All(tab.Rows), r => r.Id == "task");
        AssertNoLeak(tab.Rows);
        await DisposeAsync(vm);
    }

    [Fact]
    public async Task KickoffIsDedupedAcrossReconnectAndRedeliveredStart()
    {
        using var feed = new Feed([Snapshot("running"), Progress(1, "dispatch_start", DispatchStart()),
            Progress(2, "tool_call", ToolCall("call_1", "terminal"))]);
        var vm = await OpenAsync(feed);
        var tab = Assert.Single(vm.TaskTabs);
        Assert.Single(All(tab.Rows), r => r.Id == "task");

        // Reconnect: the server replays from the client cursor; a redelivered start never duplicates.
        feed.Initial = [Snapshot("running"), Progress(1, "dispatch_start", DispatchStart()),
            Progress(3, "tool_result", ToolResult("call_1", "terminal", error: false)), new() { SnapshotComplete = true }];
        feed.End();
        await Until(() => feed.Follows == 2 || vm.TaskFeedLost);
        vm.RetryTasks();
        await Until(() => feed.Follows == 2 && tab.Sequence == 3);
        Assert.Same(tab, Assert.Single(vm.TaskTabs));
        Assert.Single(All(tab.Rows), r => r.Id == "task");
        var tool = Assert.Single(All(tab.Rows), r => r.Kind == TranscriptKind.Tool);
        Assert.False(tool.IsStreaming); // correlated across the reconnect
        await DisposeAsync(vm);
    }

    [Fact]
    public async Task TerminalTaskFinishesUnansweredCallsWithoutInventingOutcome()
    {
        using var feed = new Feed([Snapshot("running"), Progress(1, "dispatch_start", DispatchStart()),
            Progress(2, "tool_call", ToolCall("call_1", "terminal"))]);
        var vm = await OpenAsync(feed);
        var tab = Assert.Single(vm.TaskTabs);
        tab.Open(); // watched, so it stays after the stop
        var tool = Assert.Single(All(tab.Rows), r => r.Kind == TranscriptKind.Tool);
        Assert.True(tool.IsStreaming);
        await feed.PublishAsync(Snapshot("stopped"));
        Assert.False(tool.IsStreaming);
        Assert.False(tool.DetailIsError);
        Assert.Null(tool.Duration);
        await DisposeAsync(vm);
    }

    [Fact]
    public async Task NotesShowHostTextAndEmptyNotesAreSkipped()
    {
        using var feed = new Feed([Snapshot("running"),
            Progress(1, "note", "{\"note_kind\":\"oversized_result\",\"original_kind\":\"tool_result\",\"original_bytes\":70000000,\"text\":\"Saved intact: this tool_result result (70000000 bytes) stays complete in the durable dispatch record; replay shows this note instead of the oversized payload.\"}"),
            Progress(2, "note", "{}"), Progress(3, "unknown_kind", "{\"text\":\"sk-live-SECRET\"}"),
            Progress(4, "model_response", ModelResponse(null, ("call_9", "terminal")))]); // tool-only reply: no empty prose row
        var vm = await OpenAsync(feed);
        var tab = Assert.Single(vm.TaskTabs);
        var notes = All(tab.Rows).Where(r => r.Id != "task").ToArray();
        var note = Assert.Single(notes);
        Assert.Equal(TranscriptKind.Info, note.Kind);
        Assert.StartsWith("Saved intact:", note.Text);
        Assert.Equal(4, tab.Sequence);
        AssertNoLeak(tab.Rows);
        await DisposeAsync(vm);
    }

    [Fact]
    public async Task RestoredTabPrependsOneKickoffAndDoesNotRepeatSavedReplies()
    {
        var events = Producer().Select(e => { var c = e.Clone(); c.Progress.TaskId = "t"; c.Progress.ChildId = "child"; return c; });
        using var session = new SubagentRestoreTests.Session([Snapshot("running"), .. events, new() { SnapshotComplete = true }])
        {
            Children = [SubagentRestoreTests.Child("child", "t", "running")],
            Messages = [new() { Role = "user", Text = "Run the unit tests and report failures" },
                        new() { Role = "assistant", Text = "I'll run the tests first." }]
        };
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        await Until(() => session.Delivered && vm.TaskTabs.Length == 1 && vm.TaskTabs[0].Sequence == 12);
        var rows = vm.TaskTabs[0].Rows;
        Assert.Equal("task", rows[0].Id); // prepended above the saved messages
        Assert.Single(All(rows), r => r.Id == "task");
        Assert.Contains("qwen3:14b", rows[0].Text);
        Assert.Single(All(rows), r => r.Text == "I'll run the tests first."); // saved reply not repeated
        Assert.Single(All(rows), r => r.Text == "One test fails in the parser.");
        Assert.Equal(3, All(rows).Count(r => r.Kind == TranscriptKind.Tool));
        AssertNoLeak(rows);
        Assert.Single(session.MessageReads);
    }

    [Fact]
    public async Task SavedMessagesViewIsUnchangedAndProgressReturns()
    {
        using var feed = new Feed([Snapshot("running"), .. Producer()]);
        var vm = await OpenAsync(feed);
        var tab = Assert.Single(vm.TaskTabs);
        tab.Open();
        await vm.ShowTaskMessages();
        Assert.Equal("kept", vm.TaskRows![0].Text);
        Assert.False(vm.TaskRows.Previewable);
        vm.ShowProgress();
        Assert.Same(tab.Rows, vm.TaskRows);
        Assert.Equal(TranscriptKind.Tool, All(tab.Rows).Last(r => r.Kind == TranscriptKind.Tool).Kind);
        await DisposeAsync(vm);
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 150 && !done(); i++) await Task.Delay(20);
        Assert.True(done());
    }
}
