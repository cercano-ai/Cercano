using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// A task tab renders its durable progress like the main chat: one structured kickoff
// card, genuine prose, and tool calls as inline tool lines folded under the shared
// group summary — never generic "Tool called." Info cards or raw payload text.
public class TaskTranscriptWindowTests
{
    private static readonly string[] Secrets = ["sk-live-SECRET", "/Users/dev/secret-project", "FAIL secret_test.go", "private reasoning"];

    [AvaloniaFact]
    public async Task TaskTabShowsKickoffProseAndFoldedToolCallsWithoutLeaks()
    {
        using var feed = new Feed();
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(feed, "fixture", feed.Lifetime);
        vm.Selected = Assert.Single(vm.Chats);
        await vm.HistoryLoaded;
        var window = new MainWindow { Width = 1200, Height = 900, DataContext = vm };
        window.Show();
        try
        {
            await feed.PublishAsync(new() { Task = new() { ParentId = "parent", TaskId = "t", ChildId = "child", Status = "running",
                Task = "Run the unit tests and report failures", SupportsOwnedStop = true } });
            await feed.PublishAsync(new() { SnapshotComplete = true });
            await feed.PublishAsync(Progress(1, "dispatch_start", JsonSerializer.Serialize(new
            {
                mode = "agentic", task = "Run the unit tests and report failures", work_dir = "/Users/dev/secret-project",
                provider = "ollama", model = "qwen3:14b", tier = "medium", granted_tools = new[] { "terminal", "read_file" }
            })));
            await feed.PublishAsync(Progress(2, "model_response", Response("I'll run the tests first.")));
            await feed.PublishAsync(Progress(3, "tool_call", Call("call_1", "terminal")));
            await feed.PublishAsync(Progress(4, "tool_call", Call("call_2", "read_file")));
            await Until(() => vm.TaskTabs.Length == 1);
            vm.TaskTabs[0].Open();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.False(vm.MainVisible);
            var history = window.FindControl<HistoryView>("TaskHistory")!;
            Assert.True(history.IsEffectivelyVisible);

            // Running calls show beneath the summary with a running status.
            var texts = Texts(history);
            Assert.Contains("2 tool calls (Terminal, Read_file)", texts);
            Assert.Contains("running…", texts);
            Assert.Contains("Terminal · Running Go tests", texts);

            await feed.PublishAsync(Progress(5, "tool_result", Result("call_1", "terminal", error: true)));
            await feed.PublishAsync(Progress(6, "tool_result", Result("call_2", "read_file", error: false)));
            await feed.PublishAsync(Progress(7, "model_response", Response("One test fails in the parser.")));
            window.UpdateLayout();
            texts = Texts(history);

            // Kickoff card: Info row with assignment, route, model, tier, tools.
            var all = string.Join("\n", texts);
            foreach (var expected in new[] { "Sub-agent started", "open / ollama", "qwen3:14b", "medium", "terminal", "read_file",
                         "Run the unit tests and report failures", "I'll run the tests first.", "One test fails in the parser." })
                Assert.Contains(expected, all);
            foreach (var generic in new[] { "Task started.", "Model responded.", "Tool called.", "Tool completed.", "Tool failed." })
                Assert.DoesNotContain(generic, texts);
            foreach (var secret in Secrets) Assert.DoesNotContain(secret, all);

            if (OperatingSystem.IsMacOS())
            {
                var prose = Assert.Single(history.GetVisualDescendants().OfType<SelectableTextBlock>(), t =>
                    t.Inlines?.OfType<Avalonia.Controls.Documents.Run>().Any(run => run.Text == "One test fails in the parser.") == true);
                Assert.Equal(17, prose.FontSize);
                var glyph = Assert.Single(prose.TextLayout.TextLines.SelectMany(line => line.TextRuns).OfType<ShapedTextRun>());
                Assert.Equal("Avenir Next", glyph.GlyphRun.GlyphTypeface.FamilyName);
            }

            // Completed run folds to its summary with the failure count; no preview hand-off here.
            Assert.Contains(texts, t => t.StartsWith("1 failed · ") && t.EndsWith("ms") || t.StartsWith("1 failed · ") && t.EndsWith("s")); // live-observed duration
            Assert.DoesNotContain("running…", texts);
            var toggle = Assert.Single(history.GetVisualDescendants().OfType<ToggleButton>(),
                t => t.IsEffectivelyVisible && AutomationProperties.GetName(t) == "Toggle tool group");
            Assert.DoesNotContain(history.GetVisualDescendants().OfType<Button>(),
                b => b is not ToggleButton && AutomationProperties.GetName(b) == "Examine in preview");

            // Expanding the group in the task view shows both calls with their states.
            Click(window, toggle);
            texts = Texts(history);
            Assert.Contains("Terminal · Running Go tests", texts);
            Assert.Contains("Read file", texts);
            Assert.Contains(texts, t => t.StartsWith("failed"));
            // Each member has its own detail caret (ChildToolDetailWindowTests).
            Assert.Equal(2, history.GetVisualDescendants().OfType<ToggleButton>()
                .Count(t => t.IsEffectivelyVisible && AutomationProperties.GetName(t) == "Toggle tool detail"));
            Assert.Empty(vm.PreviewTabs); // nothing was opened in the parent chat's preview
            Assert.DoesNotContain("Tool detail", vm.Status); // no detail fetch was attempted
        }
        finally { window.Close(); }
    }

    private static string Response(string text) => JsonSerializer.Serialize(new
    {
        provider = "ollama", model = "qwen3:14b",
        blocks = new object[] { new { type = "reasoning", text = "private reasoning" }, new { type = "text", text } }
    });

    private static string Call(string id, string name) =>
        JsonSerializer.Serialize(new { tool_use_id = id, tool_name = name, args = "{\"command\":\"go test --token=sk-live-SECRET\"}" });

    private static string Result(string id, string name, bool error) => JsonSerializer.Serialize(new
    {
        tool_use_id = id, tool_name = name, content = "FAIL secret_test.go in /Users/dev/secret-project", is_error = error
    });

    private static Agent.TaskSubscriptionEvent Progress(long seq, string kind, string payload) => new()
    {
        Progress = new() { TaskId = "t", ChildId = "child", Sequence = seq, Kind = kind, Iteration = 1, PayloadJson = payload }
    };

    private static List<string> Texts(Control root)
    {
        (TopLevel.GetTopLevel(root) as Window)?.UpdateLayout();
        return root.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible)
            .Select(t => t.Text ?? (t.Inlines is { } inlines ? string.Concat(inlines.OfType<Avalonia.Controls.Documents.Run>().Select(r => r.Text)) : ""))
            .ToList();
    }

    private static Button TaskTabButton(MainWindow window)
    {
        window.UpdateLayout();
        return window.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("tab") && b.IsEffectivelyVisible);
    }

    private static void Click(MainWindow window, Control button)
    {
        window.UpdateLayout();
        button.BringIntoView();
        window.UpdateLayout();
        var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window);
        Assert.NotNull(point);
        window.MouseMove(point.Value);
        window.MouseDown(point.Value, MouseButton.Left);
        window.MouseUp(point.Value, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 150 && !done(); i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(20);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(done());
    }

    private sealed class Feed : IAgentSession, ITurnSession, ITaskFeed, ITaskMessages
    {
        private readonly CancellationTokenSource lifetime = new();
        private readonly Channel<(Agent.TaskSubscriptionEvent Event, TaskCompletionSource Seen)> updates =
            Channel.CreateUnbounded<(Agent.TaskSubscriptionEvent, TaskCompletionSource)>();
        public CancellationToken Lifetime => lifetime.Token;
        public string? PinnedConversation => "parent";

        public async IAsyncEnumerable<Agent.TaskSubscriptionEvent> FollowTasksAsync(string parent,
            IReadOnlyDictionary<string, long> cursors, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            await foreach (var (item, seen) in updates.Reader.ReadAllAsync(token))
            {
                yield return item;
                seen.TrySetResult();
            }
        }

        public async Task PublishAsync(Agent.TaskSubscriptionEvent item)
        {
            var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await updates.Writer.WriteAsync((item, seen));
            for (var i = 0; i < 150 && !seen.Task.IsCompleted; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(20);
            }
            Assert.True(seen.Task.IsCompleted);
            Dispatcher.UIThread.RunJobs();
        }

        public Task<Agent.GetTaskMessagesResponse> ReadTaskMessagesAsync(string parent, string task, string child, CancellationToken token) =>
            Task.FromResult(new Agent.GetTaskMessagesResponse());
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("parent", "Parent", "", "")]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) =>
            AsyncEnumerable.Empty<HistoryPage>();
        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token) =>
            throw new NotSupportedException();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { lifetime.Cancel(); lifetime.Dispose(); }
    }
}
