using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Google.Protobuf;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Generic tool requests, unreliable plan/execution requests, and disclosure counts.
public class ApprovalRequestSummaryTests
{
    private const string Command = """{"cmd":["bash","-lc","echo 'hi' && ls"],"cwd":"/work","timeout_seconds":60,"env":{"A":"\u0061"}}""";

    [AvaloniaTheory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public Task GenericRequestIsReadableAndRoutesExactDecision(bool allow, bool destructive) =>
        WithPrompt("run_command", Command, destructive, "Server warning.", (fixture, chat, window) =>
        {
            Text(window, (destructive ? "Destructive action · " : "") + "Allow Cercano to run a command?");
            Text(window, "Tool: run_command");
            Text(window, "Server warning.");
            Text(window, "Command");
            Text(window, """bash -lc 'echo '\''hi'\'' && ls'""");
            Text(window, "Cwd");
            Text(window, "/work");
            Text(window, "Timeout seconds");
            Text(window, "60");
            Text(window, """{"A":"\u0061"}""");
            AssertHidden(window, Command);

            var exact = Toggle(window, "Exact request");
            Click(window, exact);
            window.UpdateLayout();
            Assert.IsType<SelectableTextBlock>(Text(window, Command));
            Click(window, exact);
            window.UpdateLayout();
            AssertHidden(window, Command);
            Assert.Empty(fixture.Decisions);

            var approve = Button(window, "Allow once");
            Assert.False(approve.IsDefault);
            Assert.Contains(destructive ? "action-danger" : "action-primary", approve.Classes);
            Click(window, allow ? approve : Button(window, "Deny"));
            Assert.Equal((chat, "tool-1", "prompt-1", allow, fixture.Proof), Assert.Single(fixture.Decisions));
        });

    [AvaloniaTheory]
    [InlineData("edit_file", "Allow Cercano to edit a file?")]
    [InlineData("other_tool", "Allow Cercano to use “Other tool”?")]
    [InlineData("mcp__files__run_command", "Allow Cercano to use “Run command” from the “files” server?")]
    public Task HeadingsNameTheActionWithoutHidingTheTool(string tool, string heading) =>
        WithPrompt(tool, """{"path":"a.txt"}""", false, "", (_, _, window) =>
        {
            Text(window, heading);
            Text(window, "Tool: " + tool);
            Text(window, "a.txt");
        });

    [AvaloniaFact]
    public Task GoPackagePatternIsNotReportedAsCutOff() =>
        WithPrompt("RunCommand", """{"cmd":["go","test","./..."]}""", false, "", (_, _, window) =>
        {
            Text(window, "Command");
            Text(window, "go test ./...");
        });

    [AvaloniaFact]
    public Task UnusualValuesStayVisibleAndLongTextDoesNotBuryThePath()
    {
        var content = string.Join("\\n", Enumerable.Repeat("line of content", 80));
        var args = $$"""{"content":"{{content}}","path":"a.txt","note":"safe\u202e","blank":"","tail":"cut…"}""";
        return WithPrompt("write_file", args, false, "", (_, _, window) =>
        {
            Text(window, "\"safe\\u202e\"");
            Text(window, "\"\"");
            Text(window, "Tail (may be cut off)");
            var path = Text(window, "a.txt").TranslatePoint(default, window)!.Value.Y;
            var body = Text(window, content.Replace("\\n", "\n")).TranslatePoint(default, window)!.Value.Y;
            Assert.True(path < body);
        });
    }

    [AvaloniaTheory]
    [InlineData("""{"path":"a","Path":"b"}""")]
    [InlineData("""{"path":"a","path":"b"}""")]
    [InlineData("""{"path":"a"}{"path":"b"}""")]
    [InlineData("""{"path":"a""")]
    [InlineData("{\"path\":\"a\u202e\"}")]
    [InlineData("[]")]
    [InlineData("opaque")]
    public Task MalformedOrAmbiguousGenericRequestKeepsRawText(string args) =>
        WithPrompt("write_file", args, false, "Disclosure.", (_, _, window) =>
        {
            Text(window, "Allow Cercano to write a file?");
            Text(window, "Tool: write_file");
            Text(window, "Disclosure.\n" + args);
            Assert.Contains(VisibleText(window), t => t.Text?.Contains("exact request below") == true);
            Assert.DoesNotContain(VisibleText(window), t => t.Text == "Path");
            Button(window, "Allow once");
            Button(window, "Deny");
        });

    [AvaloniaFact]
    public Task TruncatedExecutionShowsIntactFieldsAndSaysItIsIncomplete()
    {
        const string args = """{"summary":"Stage it.","goal":"Migrate the loader.","done_when":["Tests pass."],"constraints":["Keep defa""";
        return WithPrompt("request_autonomous_execution", args, false, "Disclosure.", (fixture, chat, window) =>
        {
            Text(window, "Allow Cercano to run the approved plan autonomously?");
            Text(window, "This request is incomplete: its text ends early. Review the exact request below before deciding.");
            Text(window, "Goal");
            Text(window, "Migrate the loader.");
            Text(window, "Tests pass.");
            Assert.DoesNotContain(VisibleText(window), t => t.Text is "Constraints" or "Keep defa" or "None specified.");
            Text(window, "Disclosure.\n" + args);
            AssertNoNativeReview(window);
            Click(window, Button(window, "Deny"));
            Assert.Equal((chat, "tool-1", "prompt-1", false, fixture.Proof), Assert.Single(fixture.Decisions));
        });
    }

    [AvaloniaFact]
    public Task UnexpectedPlanFieldsAreNamedAndTheRestStaysReadable()
    {
        const string args = """{"summary":"Stage it…","spec_path":42,"future":1}""";
        return WithPrompt("request_plan_approval", args, false, "", (_, _, window) =>
        {
            Text(window, "Allow Cercano to leave plan mode with this plan approved?");
            Text(window, "Summary (may be cut off)");
            Text(window, "Stage it…");
            Text(window, "This request has unexpected data: summary may be cut off; effort is missing; spec_path is not in the expected format; 1 other argument is not summarized. Review the exact request below before deciding.");
            Text(window, args);
            AssertNoNativeReview(window);
        });
    }

    [AvaloniaTheory]
    [InlineData("""{"goal":"A","Goal":"B"}""")]
    [InlineData("""{"goal":"A"}{"goal":"B"}""")]
    [InlineData("""{"goal":"A","goal":"B","constraints":["x""")]
    public Task AmbiguousExecutionIsNeverPartlySummarized(string args) =>
        WithPrompt("suggest_autonomous", args, false, "", (_, _, window) =>
        {
            Text(window, "Allow Cercano to start autonomous mode?");
            Text(window, args);
            Assert.DoesNotContain(VisibleText(window), t => t.Text == "Goal");
            AssertNoNativeReview(window);
        });

    [AvaloniaTheory]
    [InlineData("suggest_plan", "{\"reason\":\"R\"", "Additional request arguments", 1)]
    [InlineData("suggest_plan", "{\"reason\":\"R\"", "Additional request arguments", 3)]
    [InlineData("suggest_autonomous", "{\"goal\":\"G\"", "Additional details", 1)]
    [InlineData("suggest_autonomous", "{\"goal\":\"G\"", "Additional details", 3)]
    public Task DisclosureCountsTopLevelExtraArguments(string tool, string known, string label, int count)
    {
        // Nested members and commas in strings are not extra arguments.
        var extra = string.Concat(Enumerable.Range(0, count).Select(i => $$""","x{{i}}":{"a":"1,2","b":[3,4]}"""));
        return WithPrompt(tool, known + extra + "}", false, "", (_, _, window) =>
        {
            var toggle = Toggle(window, label);
            Assert.Equal($"▸ {label} ({count})", toggle.Content);
            Assert.Equal(count == 1 ? "1 argument" : $"{count} arguments", AutomationProperties.GetHelpText(toggle));
            Click(window, toggle);
            window.UpdateLayout();
            Assert.Equal($"▾ {label} ({count})", toggle.Content);
            Assert.Contains(VisibleText(window), t => t.Text?.Contains($"\"x{count - 1}\"") == true);
        });
    }

    [AvaloniaTheory]
    [InlineData("run_command", true)]
    [InlineData("request_autonomous_execution", false)]
    public Task LongRequestsKeepTheDecisionReachableAtMinimumSize(string tool, bool complete)
    {
        var text = string.Concat(Enumerable.Repeat("long words here ", 200)).Trim();
        var args = $$"""{"goal":"{{text}}","summary":"{{text}}\u2026","done_when":["{{text}}"]""" + (complete ? "}" : ",\"re");
        return WithPrompt(tool, args, false, text, (fixture, chat, window) =>
        {
            var composer = window.FindControl<ScrollViewer>("ChatInput")!;
            Assert.True(composer.TranslatePoint(default, window)!.Value.Y + composer.Bounds.Height <= window.Bounds.Height);
            if (complete)
            {
                Click(window, Toggle(window, "Exact request"));
                window.UpdateLayout();
                Text(window, args);
            }
            Click(window, Button(window, "Deny"));
            Assert.Equal((chat, "tool-1", "prompt-1", false, fixture.Proof), Assert.Single(fixture.Decisions));
        }, PaneLayout.MinimumWindowWidth, 650);
    }

    private static void AssertNoNativeReview(MainWindow window)
    {
        Button(window, "Allow once");
        Button(window, "Deny");
        Assert.Empty(window.GetVisualDescendants().OfType<ApprovalReviewView>());
    }

    private static void AssertHidden(MainWindow window, string text) =>
        Assert.DoesNotContain(VisibleText(window), t => t.Text?.Contains(text) == true);

    private static IEnumerable<TextBlock> VisibleText(MainWindow window) =>
        window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible);

    private static TextBlock Text(MainWindow window, string text)
    {
        var shown = VisibleText(window).Where(t => t.Text == text).ToArray();
        Assert.True(shown.Length == 1, $"Expected one '{text}', found {shown.Length}; rendered: " +
            string.Join(" | ", VisibleText(window).Select(t => t.Text)));
        return shown[0];
    }

    private static ToggleButton Toggle(MainWindow window, string name) => Assert.Single(
        window.GetVisualDescendants().OfType<ToggleButton>(),
        t => t.IsEffectivelyVisible && AutomationProperties.GetName(t) == name);

    private static Button Button(MainWindow window, string label) => Assert.Single(
        window.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && Equals(b.Content, label));

    private static void Click(MainWindow window, Control control)
    {
        var center = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseDown(center, MouseButton.Left);
        window.MouseUp(center, MouseButton.Left);
    }

    private static async Task WithPrompt(string tool, string args, bool destructive, string disclosure,
        Action<Fixture, string, MainWindow> check, double width = 1440, double height = 860)
    {
        using var fixture = new Fixture(tool, args, destructive, disclosure);
        var model = new WorkspaceViewModel();
        await model.LoadAsync(fixture, "fixture", default);
        var window = new MainWindow { DataContext = model, Width = width, Height = height };
        window.Show();
        try
        {
            model.Draft = "Synthetic request";
            var turn = model.Send();
            try
            {
                window.UpdateLayout();
                check(fixture, Assert.Single(model.Chats).Id, window);
            }
            finally
            {
                fixture.Finish.SetResult();
                await turn;
            }
        }
        finally { window.Close(); }
    }

    private sealed class Fixture(string tool, string args, bool destructive, string disclosure) : IAgentSession, ITurnSession, IPromptSession
    {
        public string? PinnedConversation => null;
        public ByteString Proof { get; } = ByteString.CopyFrom(new byte[32]);
        public TaskCompletionSource Finish { get; } = new();
        public List<(string Chat, string Tool, string Prompt, bool Allow, ByteString Proof)> Decisions { get; } = [];

        public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            yield return new() { ToolUseStart = new() { ToolUseId = "tool-1", ToolName = tool } };
            yield return new() { PermissionRequired = new()
            {
                ToolName = tool, ArgsJson = args, Disclosure = disclosure, Destructive = destructive,
                ToolUseId = "tool-1", InputRequestId = "prompt-1", SupportsExactDecision = true, DecisionProof = Proof
            }};
            await Finish.Task.WaitAsync(token);
            yield return new() { FinalResponse = new() };
        }

        public Task<bool> DecideAsync(string chat, string tool, string prompt, bool allow, ByteString proof, CancellationToken token)
        {
            Decisions.Add((chat, tool, prompt, allow, proof));
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ChatSummary>>([]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => AsyncEnumerable.Empty<HistoryPage>();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
