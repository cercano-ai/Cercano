using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Regression: the server persists a ViewImage result as a user turn
// [tool_result{tool_use_id}, image…]. On resume that image must not render as a
// "▶ YOU" upload; it belongs to the matching expandable tool call, shown only
// when that call's detail is expanded. Synthetic records only.
public sealed class ToolResultImageResumeWindowTests
{
    private const string Red = "iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAEElEQVR4nGP4z8AARAwQCgAf7gP9i18U1AAAAABJRU5ErkJggg==";
    private const string Blue = "iVBORw0KGgoAAAANSUhEUgAAAAMAAAABCAIAAACUgoPjAAAADUlEQVR4nGNgYPgPQQAL/gL+kc2Z/gAAAABJRU5ErkJggg==";

    private static string Image(string data) => $$"""{"type":"image","media_type":"image/png","image_data":"{{data}}"}""";
    private static string Result(string id) => $$"""{"type":"tool_result","tool_use_id":"{{id}}","content":"[loaded image/png image: shot.png]"}""";

    // Real server shape: the assistant tool_use turn, then the user tool_result turn with the image.
    private static Agent.PersistedTurn[] ServerShape() =>
    [
        new() { Id = "u1", Role = "user", Content = "Look at shot.png" },
        new()
        {
            Id = "a1", Role = "assistant", Content = "",
            ContentJson = """[{"type":"tool_use","id":"toolu_1","name":"view_image","input":{"path":"shot.png"}}]"""
        },
        new() { Id = "r1", Role = "user", Content = "", ContentJson = $"[{Result("toolu_1")},{Image(Red)}]" },
        new() { Id = "a2", Role = "assistant", Content = "It is red." }
    ];

    [AvaloniaFact]
    public async Task ResumedToolResultImageDoesNotRenderAsYou()
    {
        var (vm, window, app) = await ResumeAsync([new(false, ServerShape())]);
        try
        {
            Assert.DoesNotContain(Rows(vm), r => r.Kind == TranscriptKind.User && r.Blocks?.Any(b => b.Data != null) == true);
            Assert.Empty(YouViewsWithThumbnails(window));
            Assert.Equal(new[] { "u1", "a1", "a2" }, Rows(vm).Select(r => r.Id));
        }
        finally { Close(window, app); }
    }

    // Tool-call history rows (role "tool", one tool_use id each): two calls folded
    // into one group, each result's images only inside its own expanded call.
    private static Agent.PersistedTurn[] ToolRowHistory() =>
    [
        new()
        {
            Id = "u0", Role = "user", Content = "",
            ContentJson = $$"""[{{Image(Blue)}}]"""
        },
        new()
        {
            Id = "u1", Role = "user", Content = "Compare these",
            ContentJson = $$"""[{"type":"text","text":"Compare these"},{{Image(Blue)}}]"""
        },
        Tool("t1", "view_image: shot.png", "call-1"),
        Tool("t2", "view_image: other.png", "call-2"),
        new()
        {
            Id = "r1", Role = "user", Content = "",
            ContentJson = $"[{Result("call-1")},{Image(Red)},{Result("call-2")},{Image(Blue)},{Image(Red)}]"
        },
        new() { Id = "r2", Role = "user", Content = "", ContentJson = $"[{Result("call-unknown")},{Image(Red)}]" },
        new() { Id = "a1", Role = "assistant", Content = "Done." }
    ];

    private static Agent.PersistedTurn Tool(string id, string text, string call) => new()
    {
        Id = id, Role = "tool", Content = text,
        ContentJson = "[{\"type\":\"tool_use\",\"id\":\"" + call + "\",\"name\":\"view_image\",\"input\":{}}]"
    };

    [AvaloniaFact]
    public async Task ToolResultImagesShowOnlyInsideTheirExpandedCall()
    {
        var (vm, window, app) = await ResumeAsync([new(false, ToolRowHistory())]);
        try
        {
            Assert.Equal(new[] { "u0", "u1", "t1", "t2", "a1" }, Rows(vm).Select(r => r.Id));
            AssertUploadsPreserved(vm, window);
            Assert.Empty(ToolImageButtons(window));

            var t1 = Rows(vm).Single(r => r.Id == "t1");
            var t2 = Rows(vm).Single(r => r.Id == "t2");

            // Collapsed group, then the group open with both calls collapsed: no tool images.
            Click(window, Toggle(window, "Toggle tool group"));
            Assert.Equal(2, Toggles(window, "Toggle tool detail").Count);
            Assert.Empty(ToolImageButtons(window));

            // Expand the first call: exactly its one image, nothing under YOU.
            Click(window, Toggles(window, "Toggle tool detail")[0]);
            await Until(() => t1.HasDetail);
            Assert.Single(ToolImageButtons(window));
            Assert.Single(ToolImageButtons(ViewOf(window, t1)));
            Assert.Equal(2, YouViewsWithThumbnails(window).Count); // the two genuine uploads only

            // Expand the second call: its two images, scoped by tool_use_id.
            Click(window, Toggles(window, "Toggle tool detail")[1]);
            await Until(() => t2.HasDetail);
            Assert.Equal(2, ToolImageButtons(ViewOf(window, t2)).Count);
            Assert.Equal(3, ToolImageButtons(window).Count);

            // The existing preview pane opens a tool image.
            Click(window, ToolImageButtons(ViewOf(window, t2))[0]);
            Assert.NotNull(vm.PreviewImage);
            Assert.Equal(Convert.FromBase64String(Blue), vm.PreviewImage!.Data);

            // Collapse the first call: its image goes away again.
            Click(window, Toggles(window, "Toggle tool detail")[0]);
            Assert.False(t1.Expanded);
            Assert.Empty(ToolImageButtons(ViewOf(window, t1)));
            Assert.Equal(2, ToolImageButtons(window).Count);
        }
        finally { Close(window, app); }
    }

    [AvaloniaFact]
    public async Task ToolResultOnAnEarlierPageThanItsCallStillMatches()
    {
        var turns = ToolRowHistory();
        // Viewport-first: the newest page (with the results) arrives before the older calls.
        var (vm, window, app) = await ResumeAsync([new(false, turns[4..]), new(true, turns[..4])]);
        try
        {
            Assert.Equal(new[] { "u0", "u1", "t1", "t2", "a1" }, Rows(vm).Select(r => r.Id));
            var t1 = Rows(vm).Single(r => r.Id == "t1");
            var t2 = Rows(vm).Single(r => r.Id == "t2");
            Assert.Single(t1.ToolImages!);
            Assert.Equal(2, t2.ToolImages!.Count);
            Assert.Empty(ToolImageButtons(window));
            AssertUploadsPreserved(vm, window);
        }
        finally { Close(window, app); }
    }

    // Real persisted shape (persistence.go: Content = the text blocks, ContentJson = all
    // blocks): one assistant turn with prose and two tool_use calls, then one user turn
    // with both tool_results and their images. No role "tool" rows.
    private const string SecretArgs = "/Users/dev/secret-project/shot.png";

    private static Agent.PersistedTurn[] RealServerHistory() =>
    [
        new() { Id = "u1", Role = "user", Content = "Compare the screenshots" },
        new()
        {
            Id = "a1", Role = "assistant", Content = "Let me look at both.",
            ContentJson = "[{\"type\":\"text\",\"text\":\"Let me look at both.\"}," +
                "{\"type\":\"tool_use\",\"id\":\"toolu_a\",\"name\":\"view_image\",\"input\":{\"path\":\"" + SecretArgs + "\"}}," +
                "{\"type\":\"tool_use\",\"id\":\"toolu_b\",\"name\":\"view_image\",\"input\":{\"path\":\"other.png\"}}]"
        },
        new()
        {
            Id = "r1", Role = "user", Content = "",
            ContentJson = $"[{Result("toolu_a")},{Image(Red)},{Result("toolu_b")},{Image(Blue)}]"
        },
        new() { Id = "a2", Role = "assistant", Content = "The first is red, the second blue." }
    ];

    [AvaloniaFact]
    public async Task RealAssistantToolUseBlocksBecomeExpandableCallsHoldingTheirImages()
    {
        var (vm, window, app) = await ResumeAsync([new(false, RealServerHistory())]);
        try
        {
            var rows = Rows(vm);
            // Prose kept, then each call as its own tool row, in block order; result turn not shown.
            Assert.Equal(new[] { TranscriptKind.User, TranscriptKind.Assistant, TranscriptKind.Tool, TranscriptKind.Tool, TranscriptKind.Assistant },
                rows.Select(r => r.Kind));
            Assert.Equal("Let me look at both.", rows[1].Text);
            Assert.Null(rows[1].ToolUseId); // the prose row is not a second chevron for a call
            Assert.Equal(new[] { "toolu_a", "toolu_b" }, rows.Where(r => r.Kind == TranscriptKind.Tool).Select(r => r.ToolUseId));
            Assert.Equal(1, rows.Count(r => r.ToolUseId == "toolu_a"));
            // Raw arguments are not in the transcript and no timing is invented.
            Assert.All(rows, r => Assert.DoesNotContain("secret-project", r.Text));
            Assert.All(rows.Where(r => r.Kind == TranscriptKind.Tool), r => Assert.Equal("", TranscriptPresentation.Status(r)));
            Assert.Empty(YouViewsWithThumbnails(window));
            Assert.Empty(ToolImageButtons(window));

            var a = rows[2];
            var b = rows[3];
            Click(window, Toggle(window, "Toggle tool group"));
            Assert.Equal(2, Toggles(window, "Toggle tool detail").Count);
            Click(window, Toggles(window, "Toggle tool detail")[1]);
            await Until(() => b.HasDetail);
            Assert.Single(ToolImageButtons(ViewOf(window, b)));
            Assert.Single(ToolImageButtons(window));
            Assert.Empty(YouViewsWithThumbnails(window));
            Click(window, ToolImageButtons(ViewOf(window, b))[0]);
            Assert.Equal(Convert.FromBase64String(Blue), vm.PreviewImage!.Data);

            Click(window, Toggles(window, "Toggle tool detail")[0]);
            await Until(() => a.HasDetail);
            Assert.Single(ToolImageButtons(ViewOf(window, a)));
            Click(window, ToolImageButtons(ViewOf(window, a))[0]);
            Assert.Equal(Convert.FromBase64String(Red), vm.PreviewImage!.Data);
        }
        finally { Close(window, app); }
    }

    [AvaloniaFact]
    public async Task RealToolUseOnAnOlderPageStillGetsItsImage()
    {
        var turns = RealServerHistory();
        var (vm, window, app) = await ResumeAsync([new(false, turns[2..]), new(true, turns[..2])]);
        try
        {
            var calls = Rows(vm).Where(r => r.Kind == TranscriptKind.Tool).ToList();
            Assert.Equal(new[] { "toolu_a", "toolu_b" }, calls.Select(r => r.ToolUseId));
            Assert.Equal(Convert.FromBase64String(Red), Assert.Single(calls[0].ToolImages!).Data);
            Assert.Equal(Convert.FromBase64String(Blue), Assert.Single(calls[1].ToolImages!).Data);
            Assert.Empty(YouViewsWithThumbnails(window));
        }
        finally { Close(window, app); }
    }

    [AvaloniaFact]
    public async Task RepeatedToolUseIdAttachesNoImageToEitherCall()
    {
        var turns = RealServerHistory();
        Agent.PersistedTurn again = new()
        {
            Id = "a3", Role = "assistant", Content = "",
            ContentJson = """[{"type":"tool_use","id":"toolu_a","name":"view_image","input":{}}]"""
        };
        var (vm, window, app) = await ResumeAsync([new(false, [.. turns, again])]);
        try
        {
            var calls = Rows(vm).Where(r => r.ToolUseId == "toolu_a").ToList();
            Assert.Equal(2, calls.Count);
            Assert.All(calls, c => Assert.Null(c.ToolImages)); // ambiguous: no guess
            Assert.Single(Rows(vm).Single(r => r.ToolUseId == "toolu_b").ToolImages!);
            Assert.Empty(YouViewsWithThumbnails(window));
        }
        finally { Close(window, app); }
    }

    private static void AssertUploadsPreserved(WorkspaceViewModel vm, MainWindow window)
    {
        var captionless = Rows(vm).Single(r => r.Id == "u0");
        Assert.Equal(TranscriptKind.User, captionless.Kind);
        Assert.Single(captionless.Blocks!, b => b.Data != null);
        var captioned = Rows(vm).Single(r => r.Id == "u1");
        Assert.Equal(2, captioned.Blocks!.Count);
        Assert.Equal(2, YouViewsWithThumbnails(window).Count);
    }

    private static List<TranscriptRow> Rows(WorkspaceViewModel vm) =>
        Enumerable.Range(0, vm.Transcript.Count).Select(i => vm.Transcript[i]).ToList();

    private static List<Control> Views(MainWindow window)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        return window.GetVisualDescendants().OfType<Control>()
            .Where(c => c.GetType().Name == "TranscriptTemplate" && c.IsEffectivelyVisible).ToList();
    }

    private static List<Control> YouViewsWithThumbnails(MainWindow window) => Views(window)
        .Where(c => c.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "▶ YOU"))
        .Where(c => c.GetVisualDescendants().OfType<Button>().Any(b => b.IsEffectivelyVisible &&
            b.GetVisualDescendants().OfType<ImageSurface>().Any()))
        .ToList();

    private static List<Button> ToolImageButtons(Visual root)
    {
        if (root is MainWindow window) { window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); }
        return root.GetVisualDescendants().OfType<Button>()
            .Where(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Preview tool image").ToList();
    }

    private static Control ViewOf(MainWindow window, TranscriptRow row)
    {
        var views = Views(window);
        var panel = views.Select(v => v.GetVisualParent()).OfType<Control>().First();
        var realized = (System.Collections.IDictionary)panel.GetType()
            .GetField("realized", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(panel)!;
        Assert.True(realized.Contains(row), $"row {row.Id} not realized");
        return (Control)realized[row]!;
    }

    private static List<ToggleButton> Toggles(MainWindow window, string name)
    {
        Views(window);
        return window.GetVisualDescendants().OfType<ToggleButton>()
            .Where(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == name)
            .OrderBy(b => b.TranslatePoint(default, window)?.Y ?? 0).ToList();
    }

    private static ToggleButton Toggle(MainWindow window, string name) => Assert.Single(Toggles(window, name));

    private static void Click(MainWindow window, Control control)
    {
        Assert.True(control.Bounds.Width > 0 && control.Bounds.Height > 0, $"{control} must be arranged.");
        var point = control.TranslatePoint(new Avalonia.Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        Avalonia.Headless.HeadlessWindowExtensions.MouseMove(window, point);
        Avalonia.Headless.HeadlessWindowExtensions.MouseDown(window, point, Avalonia.Input.MouseButton.Left);
        Avalonia.Headless.HeadlessWindowExtensions.MouseUp(window, point, Avalonia.Input.MouseButton.Left);
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    private static void Close(MainWindow window, CancellationTokenSource app)
    {
        window.Close();
        app.Cancel();
        app.Dispose();
    }

    private static async Task<(WorkspaceViewModel, MainWindow, CancellationTokenSource)> ResumeAsync(HistoryPage[] pages)
    {
        var app = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var mine = new Session("mine", pages);
        var saved = new Session("saved", pages);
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
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Assert.Equal("saved", vm.Selected?.Id);
        return (vm, window, app);
    }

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

    private sealed class Session(string pin, HistoryPage[] pages) : IAgentSession, ITurnSession, IToolDetailSession
    {
        public string? PinnedConversation => pin;

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("mine", "Mine", "", ""), new("saved", "Saved chat", "", "")]);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            if (id == "saved") foreach (var page in pages) yield return page;
        }

        public Task<ToolCallDetail?> ReadToolCallAsync(string chat, string toolUseId, CancellationToken token) =>
            Task.FromResult<ToolCallDetail?>(new("view_image", """{"path":"shot.png"}""", "[loaded image/png image: shot.png]", false, 0));

        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token) =>
            throw new NotSupportedException();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
