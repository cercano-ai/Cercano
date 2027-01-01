using System.Runtime.CompilerServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Terminal parity (cli scrollback_tool.go renderToolGroupSpans): a call on its own shows its command,
// a folded member of a group says what it does, and an expanded call shows its exact arguments.
public class CollapsedChildCallWindowTests
{
    private const string Status = """{"cmd":["git","status","--porcelain"]}""";
    private const string Log = """{"cmd":["git","log","--oneline"]}""";

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CommandStandsAloneThenReadsAsAnActivityInsideAGroup(bool replayed)
    {
        using var session = new Session { Replayed = replayed };
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "fixture", default);
        vm.Selected = Assert.Single(vm.Chats);
        var window = new MainWindow { Width = 1200, Height = 900, DataContext = vm };
        window.Show();
        try
        {
            await Until(() => vm.TaskTabs.Length == 1 && vm.TaskTabs[0].Sequence == 2);
            vm.TaskTabs[0].Open();
            Settle(window);
            var history = window.FindControl<HistoryView>("TaskHistory")!;
            Assert.Contains("RunCommand · git status --porcelain", Text(history));

            session.More.SetResult();
            await Until(() => vm.TaskTabs[0].Sequence == 4);
            Settle(window);
            Assert.Contains("2 tool calls · Checking Git branch state and history", Text(history));
            Assert.DoesNotContain("--porcelain", Text(history));

            Click(window, Assert.Single(Toggles(history, "Toggle tool group")));
            Assert.Contains("RunCommand · Checking worktree cleanliness", Text(history));
            Assert.Contains("RunCommand · Reviewing recent commit history", Text(history));
            Assert.DoesNotContain("--porcelain", Text(history));

            Click(window, Toggles(history, "Toggle tool detail")[0]);
            Assert.Contains("--porcelain", Text(history)); // exact arguments
            Assert.DoesNotContain("Checking worktree cleanliness", Text(history));
            Assert.Contains("Reviewing recent commit history", Text(history)); // the sibling stays folded

            Click(window, Toggles(history, "Toggle tool detail")[0]);
            Assert.Contains("Checking worktree cleanliness", Text(history));
            Assert.DoesNotContain("--porcelain", Text(history));
        }
        finally { window.Close(); }
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 150 && !done(); i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(20);
        }
        Assert.True(done());
    }

    private static void Settle(MainWindow window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static ToggleButton[] Toggles(Control root, string name) => root.GetVisualDescendants().OfType<ToggleButton>()
        .Where(t => t.IsEffectivelyVisible && AutomationProperties.GetName(t) == name)
        .OrderBy(t => t.TranslatePoint(default, root)!.Value.Y).ToArray();

    private static string Text(Control root) => string.Join("\n", root.GetVisualDescendants().OfType<TextBlock>()
        .Where(t => t.IsEffectivelyVisible)
        .Select(t => string.IsNullOrEmpty(t.Text) ? string.Concat(t.Inlines?.OfType<Run>().Select(r => r.Text) ?? []) : t.Text));

    private static void Click(MainWindow window, Control button)
    {
        var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Settle(window);
    }

    private sealed class Session : IAgentSession, ITurnSession, ITaskFeed, IChildToolDetails
    {
        public bool Replayed { get; init; }
        public TaskCompletionSource More { get; } = new();
        public string? PinnedConversation => "parent";

        public Task<ToolCallDetail?> ReadChildToolCallAsync(string parent, string child, string toolUseId, CancellationToken token) =>
            Task.FromResult<ToolCallDetail?>(new("RunCommand", toolUseId == "c1" ? Status : Log, "ok", false, 0));

        public async IAsyncEnumerable<Agent.TaskSubscriptionEvent> FollowTasksAsync(string parent,
            IReadOnlyDictionary<string, long> cursors, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield return new() { Task = new() { ParentId = parent, TaskId = "t", ChildId = "child", Status = "running", Task = "Work" } };
            if (!Replayed) yield return new() { SnapshotComplete = true };
            yield return Progress(1, "tool_call", new { tool_use_id = "c1", tool_name = "RunCommand", args = Status });
            yield return Progress(2, "tool_result", new { tool_use_id = "c1", tool_name = "RunCommand", content = "ok" });
            await More.Task.WaitAsync(token);
            yield return Progress(3, "tool_call", new { tool_use_id = "c2", tool_name = "RunCommand", args = Log });
            yield return Progress(4, "tool_result", new { tool_use_id = "c2", tool_name = "RunCommand", content = "ok" });
            if (Replayed) yield return new() { SnapshotComplete = true };
            await Task.Delay(Timeout.Infinite, token);
        }

        private static Agent.TaskSubscriptionEvent Progress(long sequence, string kind, object payload) => new()
        {
            Progress = new() { TaskId = "t", ChildId = "child", Sequence = sequence, Kind = kind, PayloadJson = JsonSerializer.Serialize(payload) }
        };

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("parent", "Parent", "", "")]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => AsyncEnumerable.Empty<HistoryPage>();
        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token) =>
            throw new NotSupportedException();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
