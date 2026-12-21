using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public class FindInChatTests
{
    private static RawInputModifiers Shortcut => OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;

    [AvaloniaFact]
    public void ShortcutFindsReadableOccurrencesAndWrapsWithoutChangingTheDraft()
    {
        var vm = new WorkspaceViewModel { Draft = "needle in draft" };
        var rows = vm.Transcript;
        rows.Append(new("user", TranscriptKind.User, "hidden flat text", [
            new("Needle NEEDLE", "text/plain", null), new("hidden image text", "image/png", [])
        ], (_, _) => { }));
        rows.Append(new("tool", TranscriptKind.Tool, "needle hidden tool text"));
        rows.Append(new("recap", TranscriptKind.Recap, "needle hidden recap"));
        rows.Append(new("reply", TranscriptKind.Assistant, "A needle in the answer"));
        var window = new MainWindow { DataContext = vm };
        window.Show();
        try
        {
            var editor = Assert.IsAssignableFrom<TextBox>(window.FindControl<ChatEditor>("Composer")!.Child);
            editor.Focus();
            Key(window, PhysicalKey.F, Shortcut);
            var query = window.FindControl<TextBox>("FindQuery")!;
            Assert.True(query.IsFocused);
            SetQuery(query, "needle");
            Assert.Equal("1 of 3", Count(window));
            Assert.Equal("user", rows.ScrollBookmark?.Id);
            Key(window, PhysicalKey.Enter, RawInputModifiers.Shift);
            Assert.Equal("3 of 3", Count(window));
            Assert.Equal("reply", rows.ScrollBookmark?.Id);
            Key(window, PhysicalKey.Enter);
            Assert.Equal("1 of 3", Count(window));
            Key(window, PhysicalKey.Enter);
            Assert.Equal("2 of 3", Count(window));
            Assert.Equal("user", rows.ScrollBookmark?.Id);

            SetQuery(query, "hidden");
            Assert.Equal("No matches", Count(window));
            Assert.False(window.FindControl<Button>("FindNext")!.IsEnabled);
            SetQuery(query, "YOU");
            Assert.Equal("No matches", Count(window));
            Key(window, PhysicalKey.Escape);
            Assert.False(window.FindControl<Border>("FindBar")!.IsVisible);
            Assert.True(editor.IsFocused);
            Assert.Equal("needle in draft", vm.Draft);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void FindsOffscreenReadablePhrasesAndUnicodeWithoutJoiningSeparatedText()
    {
        var vm = new WorkspaceViewModel();
        for (int i = 0; i < 10_000; i++)
            vm.Transcript.Append(new($"row-{i}", TranscriptKind.Assistant, "Synthetic message"));
        vm.Transcript.Append(new("last", TranscriptKind.Assistant, "ſpace\r\nKelvin K and e\u0301\n\nbarrier"));
        var window = new MainWindow { DataContext = vm };
        window.Show();
        try
        {
            Key(window, PhysicalKey.F, Shortcut);
            var query = window.FindControl<TextBox>("FindQuery")!;
            SetQuery(query, "space kelvin k");
            Assert.Equal("1 of 1", Count(window));
            Assert.Equal("last", vm.Transcript.ScrollBookmark?.Id);
            SetQuery(query, "spacekelvin");
            Assert.Equal("No matches", Count(window));
            SetQuery(query, "and e");
            Assert.Equal("No matches", Count(window)); // A partial grapheme isn't a hit.
            SetQuery(query, "e\u0301 barrier");
            Assert.Equal("No matches", Count(window));
            SetQuery(query, "e\u0301");
            Assert.Equal("1 of 1", Count(window));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void NavigatesAcrossRowsWithMoreThanOneHundredThousandMatches()
    {
        var vm = new WorkspaceViewModel();
        var rows = vm.Transcript;
        rows.Append(new("many", TranscriptKind.Assistant, new string('x', 100_000)));
        rows.Append(new("last", TranscriptKind.Assistant, "x"));
        var window = new MainWindow { DataContext = vm };
        window.Show();
        try
        {
            Key(window, PhysicalKey.F, Shortcut);
            SetQuery(window.FindControl<TextBox>("FindQuery")!, "x");
            Assert.Equal("1 of 100001", Count(window));
            Assert.Equal("many", rows.ScrollBookmark?.Id);

            Key(window, PhysicalKey.Enter, RawInputModifiers.Shift);
            Assert.Equal("100001 of 100001", Count(window));
            Assert.Equal("last", rows.ScrollBookmark?.Id);
            Key(window, PhysicalKey.Enter, RawInputModifiers.Shift);
            Assert.Equal("100000 of 100001", Count(window));
            Assert.Equal("many", rows.ScrollBookmark?.Id);
            Key(window, PhysicalKey.Enter);
            Assert.Equal("100001 of 100001", Count(window));
            Assert.Equal("last", rows.ScrollBookmark?.Id);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void UpdatesPreserveTheActiveOccurrenceAndChatReplacementDropsOldMatches()
    {
        var vm = new WorkspaceViewModel { Selected = new("one", "One", "", "") };
        var rows = vm.Transcript;
        rows.Append(new("stream", TranscriptKind.Assistant, "need", streaming: true));
        var window = new MainWindow { DataContext = vm };
        window.Show();
        try
        {
            Key(window, PhysicalKey.F, Shortcut);
            SetQuery(window.FindControl<TextBox>("FindQuery")!, "needle");
            Assert.Equal("No matches", Count(window));
            rows.AppendDelta("stream", "le");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("1 of 1", Count(window));
            rows.Prepend([new("earlier", TranscriptKind.User, "Needle")]);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("2 of 2", Count(window));
            Assert.Equal("stream", rows.ScrollBookmark?.Id);

            vm.Selected = new("two", "Two", "", "");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("No matches", Count(window));
            vm.Transcript.Append(new("new", TranscriptKind.Assistant, "needle needle"));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("1 of 2", Count(window));
            Assert.Equal("new", vm.Transcript.ScrollBookmark?.Id);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task OnlyTheDisplayedTranscriptIsSearchedAndSettingsKeepsItsShortcut()
    {
        using var session = new TaskFixture();
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "fixture", default);
        vm.Selected = Assert.Single(vm.Chats);
        await vm.HistoryLoaded;
        await vm.TaskReader;
        vm.Transcript.Append(new("main", TranscriptKind.User, "needle needle"));
        var window = new MainWindow { DataContext = vm };
        window.Show();
        try
        {
            Key(window, PhysicalKey.F, Shortcut);
            SetQuery(window.FindControl<TextBox>("FindQuery")!, "needle");
            Assert.Equal("1 of 2", Count(window));
            Assert.Single(vm.TaskTabs).Open();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("No matches", Count(window)); // Task progress is not a chat message.
            await vm.ShowTaskMessages();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("1 of 1", Count(window));
            Assert.Equal("main", vm.Transcript.ScrollBookmark?.Id);
            Assert.NotNull(vm.TaskRows!.ScrollBookmark);
            vm.ShowMain();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("1 of 2", Count(window));

            Key(window, PhysicalKey.Comma, Shortcut);
            var settings = window.FindControl<Grid>("SettingsRoot")!;
            Assert.True(settings.IsVisible);
            Key(window, PhysicalKey.F, Shortcut);
            Assert.False(window.FindControl<TextBox>("FindQuery")!.IsFocused);
            Key(window, PhysicalKey.Escape);
            Assert.False(settings.IsVisible);
            Assert.True(window.FindControl<Border>("FindBar")!.IsVisible);
            Key(window, PhysicalKey.Escape);
            Assert.False(window.FindControl<Border>("FindBar")!.IsVisible);
        }
        finally { window.Close(); }
    }

    private static string? Count(MainWindow window) => window.FindControl<TextBlock>("FindCount")!.Text;

    private static void SetQuery(TextBox query, string text)
    {
        query.Text = text;
        Dispatcher.UIThread.RunJobs();
    }

    private static void Key(MainWindow window, PhysicalKey key, RawInputModifiers mods = RawInputModifiers.None)
    {
        window.KeyPressQwerty(key, mods);
        window.KeyReleaseQwerty(key, mods);
    }

    private sealed class TaskFixture : IAgentSession, ITaskFeed, ITaskMessages
    {
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("chat", "Fixture", "", "")]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) =>
            AsyncEnumerable.Empty<HistoryPage>();
        public IAsyncEnumerable<Agent.TaskSubscriptionEvent> FollowTasksAsync(string parent,
            IReadOnlyDictionary<string, long> cursors, CancellationToken token) => new Agent.TaskSubscriptionEvent[]
            {
                new() { Task = new() { TaskId = "task", ChildId = "child", Task = "needle", Status = "completed" } },
                new() { SnapshotComplete = true }
            }.ToAsyncEnumerable();
        public Task<Agent.GetTaskMessagesResponse> ReadTaskMessagesAsync(string parent, string task, string child,
            CancellationToken token) => Task.FromResult<Agent.GetTaskMessagesResponse>(new()
            {
                Messages = { new Agent.TaskMessage { Role = "assistant", Text = "needle" },
                    new Agent.TaskMessage { Role = "reasoning", Text = "needle" } }
            });
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
