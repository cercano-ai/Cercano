using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Regression: after resuming a saved chat, the user's saved prompt text must be
// visibly rendered in the transcript (non-empty text, non-zero height), whatever
// shape the persisted user turn takes. The server's PersistTurn stores user turns as
// flat Content plus a content_json block array; tool_result-only user turns carry
// empty Content and must not render as an empty "▶ YOU" box. Synthetic records only.
public sealed class SavedUserPromptResumeWindowTests
{
    public static TheoryData<string> Cases => ["plain", "structured", "structured-json-only"];

    // A synthetic saved user turn for each case, in the shape the agent streams on resume.
    private static Agent.PersistedTurn UserTurn(string shape) => shape switch
    {
        // Legacy/plain: flat text only.
        "plain" => new() { Id = "u1", Role = "user", Content = "Refactor the parser module please" },
        // PersistTurn: Content = concatenated text blocks, content_json = text-only block array.
        "structured" => new()
        {
            Id = "u1", Role = "user", Content = "Refactor the parser module please",
            ContentJson = """[{"type":"text","text":"Refactor the parser module please"}]"""
        },
        // Text only in the lossless block array (flat fallback absent).
        "structured-json-only" => new()
        {
            Id = "u1", Role = "user", Content = "",
            ContentJson = """[{"type":"text","text":"Refactor the parser module please"}]"""
        },
        _ => throw new ArgumentOutOfRangeException(nameof(shape))
    };

    private static Agent.PersistedTurn[] SavedHistory(string shape) =>
    [
        UserTurn(shape),
        new()
        {
            Id = "a1", Role = "assistant", Content = "",
            ContentJson = """[{"type":"tool_use","id":"toolu_1","name":"read_file","input":{"path":"parser.go"}}]"""
        },
        // tool_result-only user turn: empty Content, as PersistTurn writes it.
        new()
        {
            Id = "r1", Role = "user", Content = "",
            ContentJson = """[{"type":"tool_result","tool_use_id":"toolu_1","content":"package parser"}]"""
        },
        new() { Id = "a2", Role = "assistant", Content = "I refactored the parser." },
        new() { Id = "u2", Role = "user", Content = "Thanks, now add tests" },
        new() { Id = "a3", Role = "assistant", Content = "Added tests." }
    ];

    [AvaloniaTheory]
    [MemberData(nameof(Cases))]
    public async Task ResumedSavedUserPromptRendersVisibleText(string shape)
    {
        var (vm, window, app) = await ResumeAsync(shape);
        try
        {
            // Row probe: the projected transcript row carries the prompt text.
            var row = Assert.Single(Enumerable.Range(0, vm.Transcript.Count).Select(i => vm.Transcript[i]),
                r => r.Id == "u1");
            Assert.Equal(TranscriptKind.User, row.Kind);
            var rowText = row.Blocks is { } blocks ? string.Concat(blocks.Select(b => b.Text)) : row.Text;
            Assert.True(rowText == "Refactor the parser module please",
                $"[{shape}] row text was '{rowText}' (row.Text='{row.Text}', blocks={row.Blocks?.Count.ToString() ?? "null"})");

            // View probe: the realized template shows that text, visibly, with height.
            var view = RealizedView(window, row);
            var texts = view.GetVisualDescendants().OfType<SelectableTextBlock>()
                .Where(t => !string.IsNullOrEmpty(Rendered(t))).ToList();
            var prompt = texts.FirstOrDefault(t => Rendered(t) == "Refactor the parser module please");
            Assert.True(prompt != null,
                $"[{shape}] rendered texts: [{string.Join(" | ", texts.Select(Rendered))}]");
            Assert.True(prompt!.IsEffectivelyVisible, $"[{shape}] prompt text not visible");
            Assert.True(prompt.Bounds.Height >= 20, $"[{shape}] prompt text height {prompt.Bounds.Height}");
            Assert.True(view.Bounds.Height > prompt.Bounds.Height, $"[{shape}] row height {view.Bounds.Height}");

            // Later plain prompt still renders too.
            var later = RealizedView(window, vm.Transcript[vm.Transcript.IndexOf("u2")]);
            Assert.Contains(later.GetVisualDescendants().OfType<SelectableTextBlock>(),
                t => Rendered(t) == "Thanks, now add tests" && t.IsEffectivelyVisible && t.Bounds.Height > 0);
        }
        finally { window.Close(); app.Cancel(); app.Dispose(); }
    }

    [AvaloniaFact]
    public async Task ResumedToolResultOnlyUserTurnRendersNoEmptyPromptBox()
    {
        var (vm, window, app) = await ResumeAsync("plain");
        try
        {
            // Every visible user ("▶ YOU") row must show non-empty text; a tool_result-only
            // user turn (empty Content) must not produce an empty prompt box.
            var empty = window.GetVisualDescendants().OfType<Control>()
                .Where(c => c.GetType().Name == "TranscriptTemplate" && c.IsEffectivelyVisible)
                .Where(c => c.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "▶ YOU"))
                .Where(c => !c.GetVisualDescendants().OfType<SelectableTextBlock>()
                    .Any(t => !string.IsNullOrWhiteSpace(Rendered(t))))
                .ToList();
            var rows = Enumerable.Range(0, vm.Transcript.Count).Select(i => vm.Transcript[i]).ToList();
            var r1 = rows.FirstOrDefault(r => r.Id == "r1");
            Assert.True(empty.Count == 0,
                $"{empty.Count} empty '▶ YOU' box(es); r1 row: kind={r1?.Kind}, text='{r1?.Text}', heights=[{string.Join(",", empty.Select(e => e.Bounds.Height))}]");
        }
        finally { window.Close(); app.Cancel(); app.Dispose(); }
    }

    private static async Task<(WorkspaceViewModel, MainWindow, CancellationTokenSource)> ResumeAsync(string shape)
    {
        var app = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var mine = new Session("mine", shape);
        var saved = new Session("saved", shape);
        var vm = new WorkspaceViewModel();
        SetInternal(vm, "AdoptChat", new Action<IAgentSession>(_ => { }));
        SetInternal(vm, "ResumeOwner", new Func<string, CancellationToken, Task<IAgentSession>>((_, _) =>
            Task.FromResult<IAgentSession>(saved)));
        await vm.LoadAsync(mine, "fixture", app.Token);
        await vm.HistoryLoaded;
        var window = new MainWindow { Width = 1400, Height = 1400, DataContext = vm };
        window.Show();
        vm.Selected = vm.Chats.Single(c => c.Id == "saved");
        await vm.HistoryLoaded;
        await Until(() => vm.CanResumeChat);
        await vm.ResumeChat();
        await vm.HistoryLoaded;
        Assert.Equal(new[] { "u1", "a1", "a2", "u2", "a3" },
            Enumerable.Range(0, vm.Transcript.Count).Select(i => vm.Transcript[i].Id));
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Assert.Equal("saved", vm.Selected?.Id);
        return (vm, window, app);
    }

    private static Control RealizedView(MainWindow window, TranscriptRow row)
    {
        window.UpdateLayout();
        var views = window.GetVisualDescendants().OfType<Control>()
            .Where(c => c.GetType().Name == "TranscriptTemplate" && c.IsEffectivelyVisible).ToList();
        var panel = views.Select(v => v.GetVisualParent()).OfType<Control>().First();
        var realized = (System.Collections.IDictionary)panel.GetType()
            .GetField("realized", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(panel)!;
        Assert.True(realized.Contains(row), $"row {row.Id} not realized ({realized.Count} realized)");
        return (Control)realized[row]!;
    }

    private static string? Rendered(SelectableTextBlock text) =>
        text.Inlines is { Count: > 0 } inlines ? string.Concat(inlines.OfType<Run>().Select(r => r.Text)) : text.Text;

    private static void SetInternal(WorkspaceViewModel vm, string name, object value) =>
        typeof(WorkspaceViewModel).GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, value);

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

    private sealed class Session(string pin, string shape) : IAgentSession, ITurnSession
    {
        public string? PinnedConversation => pin;

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("mine", "Mine", "", ""), new("saved", "Saved chat", "", "")]);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            if (id == "saved") yield return new HistoryPage(false, SavedHistory(shape));
        }

        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token) =>
            throw new NotSupportedException();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
