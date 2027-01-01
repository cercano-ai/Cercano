using System.Runtime.CompilerServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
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

// Clicking through a sub-agent tab: folded group, member with its command, exact detail, collapse.
public class ChildToolDetailWindowTests
{
    [AvaloniaFact]
    public async Task GroupMemberExpandsToExactChildDetailAndCollapses()
    {
        using var session = new Session();
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "fixture", default);
        vm.Selected = Assert.Single(vm.Chats);
        var window = new MainWindow { Width = 1200, Height = 900, DataContext = vm };
        window.Show();
        try
        {
            for (var i = 0; i < 150 && (vm.TaskTabs.Length == 0 || vm.TaskTabs[0].Sequence != 4); i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(20);
            }
            Assert.Single(vm.TaskTabs).Open();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var history = window.FindControl<HistoryView>("TaskHistory")!;
            Assert.DoesNotContain("Bash · Running Go tests", Text(history));

            Click(window, Assert.Single(Toggles(history, "Toggle tool group")));
            Assert.Contains("Bash · Running Go tests", Text(history));
            Assert.Contains("Read · main.go", Text(history));
            Assert.Empty(session.Reads);

            Click(window, Toggles(history, "Toggle tool detail")[0]);
            Assert.Equal(("parent", "child", "c1"), Assert.Single(session.Reads));
            Assert.Contains("recorded output c1", Text(history));
            Assert.Contains("\"cmd\"", Text(history));
            Assert.Contains("Read · main.go", Text(history)); // the sibling keeps its own state

            Click(window, Toggles(history, "Toggle tool detail")[0]);
            Assert.DoesNotContain("recorded output", Text(history));
            Assert.Contains("Bash · Running Go tests", Text(history));
            Assert.Empty(vm.PreviewTabs);
        }
        finally { window.Close(); }
    }

    // Everything a screen reader or tooltip can reach, live and replayed, before and after exact detail.
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AccessibleTextHoldsNoCredentialUntilTheOwnerExpandsTheCall(bool replayed)
    {
        const string canary = "hunter2canary";
        using var session = new Session { Command = """{"cmd":["mysql","-phunter2canary","db"]}""", Replayed = replayed };
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "fixture", default);
        vm.Selected = Assert.Single(vm.Chats);
        var window = new MainWindow { Width = 1200, Height = 900, DataContext = vm };
        window.Show();
        try
        {
            for (var i = 0; i < 150 && (vm.TaskTabs.Length == 0 || vm.TaskTabs[0].Sequence != 4); i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(20);
            }
            Assert.Single(vm.TaskTabs).Open();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var history = window.FindControl<HistoryView>("TaskHistory")!;
            Assert.DoesNotContain(canary, Accessible(window));
            Click(window, Assert.Single(Toggles(history, "Toggle tool group")));
            Assert.Contains("Bash · mysql …", Accessible(window));
            Assert.DoesNotContain(canary, Accessible(window));

            Click(window, Toggles(history, "Toggle tool detail")[0]);
            Assert.Contains(canary, Text(history));
            Click(window, Toggles(history, "Toggle tool detail")[0]);
            Assert.DoesNotContain(canary, Accessible(window));
        }
        finally { window.Close(); }
    }

    // Two chats whose sub-agents reuse every task, child, row and call id: detail opened in one never
    // shows in the other, on the main tab, or in the first again until it is asked for.
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExactDetailNeverCrossesTabsOrChats(bool pending)
    {
        const string canary = "hunter2canary";
        using var session = new Session
        {
            Command = """{"cmd":["mysql","-phunter2canary","db"]}""", OtherChat = true, Pinned = null
        };
        if (pending) session.Gate = new();
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "fixture", default);
        var window = new MainWindow { Width = 1200, Height = 900, DataContext = vm };
        window.Show();
        try
        {
            session.Pinned = "parent";
            var history = await OpenGroupAsync(window, vm, "parent");
            Click(window, Toggles(history, "Toggle tool detail")[0]);
            Assert.Single(session.Reads);
            if (!pending)
            {
                Assert.Contains(canary, Accessible(window));
                vm.ShowMain();
                Settle(window);
                Assert.DoesNotContain(canary, Accessible(window));
            }

            session.Pinned = "other";
            history = await OpenGroupAsync(window, vm, "other");
            session.Gate?.SetResult();
            await Task.Delay(50);
            Settle(window);
            Assert.DoesNotContain(canary, Accessible(window));
            Assert.All(Toggles(history, "Toggle tool detail"), toggle => Assert.False(toggle.IsChecked));

            session.Pinned = "parent";
            await OpenGroupAsync(window, vm, "parent");
            Assert.DoesNotContain(canary, Accessible(window));
            Assert.Single(session.Reads);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task DetailArrivingAfterOwnershipEndsIsNotShown()
    {
        const string canary = "hunter2canary";
        using var session = new Session { Command = """{"cmd":["mysql","-phunter2canary","db"]}""", Gate = new() };
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "fixture", default);
        var window = new MainWindow { Width = 1200, Height = 900, DataContext = vm };
        window.Show();
        try
        {
            var history = await OpenGroupAsync(window, vm, "parent");
            Click(window, Toggles(history, "Toggle tool detail")[0]);
            Assert.Single(session.Reads);
            session.Pinned = "someone-else";
            session.Gate.SetResult();
            await Task.Delay(50);
            Settle(window);
            Assert.DoesNotContain(canary, Accessible(window));
        }
        finally { window.Close(); }
    }

    private static async Task<HistoryView> OpenGroupAsync(MainWindow window, WorkspaceViewModel vm, string chat)
    {
        vm.Selected = vm.Chats.Single(c => c.Id == chat);
        for (var i = 0; i < 150 && (vm.TaskTabs.Length == 0 || vm.TaskTabs[0].Sequence != 4); i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(20);
        }
        Assert.Single(vm.TaskTabs).Open();
        Settle(window);
        var history = window.FindControl<HistoryView>("TaskHistory")!;
        Click(window, Assert.Single(Toggles(history, "Toggle tool group")));
        Assert.Equal(2, Toggles(history, "Toggle tool detail").Length);
        return history;
    }

    private static void Settle(MainWindow window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static string Accessible(Control root)
    {
        var found = new List<string?>();
        void Visit(AutomationPeer peer)
        {
            found.Add(peer.GetName());
            found.Add(peer.GetHelpText());
            found.Add(peer.GetProvider<IValueProvider>()?.Value);
            foreach (var child in peer.GetChildren()) Visit(child);
        }
        Visit(ControlAutomationPeer.CreatePeerForElement(root));
        found.AddRange(root.GetVisualDescendants().OfType<Control>().Select(c => ToolTip.GetTip(c)?.ToString()));
        return string.Join("\n", found) + "\n" + Text(root);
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
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private sealed class Session : IAgentSession, ITurnSession, ITaskFeed, IChildToolDetails
    {
        public string Command { get; init; } = """{"cmd":["go","test","./..."]}""";
        public bool Replayed { get; init; } = true;
        public string? Pinned = "parent";
        public string? PinnedConversation => Pinned;
        public bool OtherChat { get; init; }
        public TaskCompletionSource? Gate;
        public List<(string, string, string)> Reads { get; } = [];

        public async Task<ToolCallDetail?> ReadChildToolCallAsync(string parent, string child, string toolUseId, CancellationToken token)
        {
            Reads.Add((parent, child, toolUseId));
            if (Gate != null) await Gate.Task;
            return new("Bash", Command, $"recorded output {toolUseId}", false, 0);
        }

        public async IAsyncEnumerable<Agent.TaskSubscriptionEvent> FollowTasksAsync(string parent,
            IReadOnlyDictionary<string, long> cursors, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield return new() { Task = new() { ParentId = parent, TaskId = "t", ChildId = "child", Status = "running", Task = "Work" } };
            if (!Replayed) yield return new() { SnapshotComplete = true };
            yield return Progress(1, "tool_call", new { tool_use_id = "c1", tool_name = "Bash", args = Command });
            yield return Progress(2, "tool_result", new { tool_use_id = "c1", tool_name = "Bash", content = "recorded output c1" });
            yield return Progress(3, "tool_call", new { tool_use_id = "c2", tool_name = "Read", args = """{"path":"main.go"}""" });
            yield return Progress(4, "tool_result", new { tool_use_id = "c2", tool_name = "Read", content = "recorded output c2" });
            if (Replayed) yield return new() { SnapshotComplete = true };
            await Task.Delay(Timeout.Infinite, token);
        }

        private static Agent.TaskSubscriptionEvent Progress(long sequence, string kind, object payload) => new()
        {
            Progress = new() { TaskId = "t", ChildId = "child", Sequence = sequence, Kind = kind, PayloadJson = JsonSerializer.Serialize(payload) }
        };

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>(OtherChat
                ? [new("parent", "Parent", "", ""), new("other", "Other", "", "")] : [new("parent", "Parent", "", "")]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => AsyncEnumerable.Empty<HistoryPage>();
        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token) =>
            throw new NotSupportedException();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
