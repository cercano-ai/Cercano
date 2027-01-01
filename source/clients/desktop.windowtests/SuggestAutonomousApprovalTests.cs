using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Google.Protobuf;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// suggest_autonomous is the direct (no prior plan) autonomous entry gate.
public class SuggestAutonomousApprovalTests
{
    private const string Tool = "suggest_autonomous";
    private const string Heading = "Start autonomous mode with this run brief?";
    private const string Consequences =
        "Tool permissions still apply. If you choose Not now, autonomous mode does not start and this turn ends.";
    private const string Brief = """{"reason":"The user asked for a hands-off run.","goal":"Migrate the configuration loader.","done_when":["Compatibility tests pass."],"constraints":["Preserve existing defaults."],"review_points":["Check fallback behavior."]}""";

    [AvaloniaFact]
    public Task MinimalBriefShowsNativeReview() =>
        WithPrompt("""{"goal":"Ship it."}""", false, "", (_, _, window) =>
        {
            Text(window, Heading);
            Text(window, "Ship it.");
            Button(window, "Start autonomous run");
            Button(window, "Not now");
            Assert.DoesNotContain(VisibleText(window), t => t.Text?.Contains("Allow") == true);
        });

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task FullBriefRendersTruthfullyAndRoutesExactDecision(bool allow) =>
        WithPrompt(Brief, false, "", (fixture, chat, window) =>
        {
            var heading = Text(window, Heading);
            Assert.NotNull(heading.FindAncestorOfType<ApprovalReviewView>());
            foreach (var value in new[] { "Reason", "The user asked for a hands-off run.", "Goal", "Migrate the configuration loader.",
                         "Completion criteria", "Compatibility tests pass.", "Constraints", "Preserve existing defaults.",
                         "Review points", "Check fallback behavior.", Consequences })
                Text(window, value);
            // No prior plan is implied when the brief names none.
            Assert.DoesNotContain(VisibleText(window), t => t.Text is { } s &&
                (s.Contains("approved plan", StringComparison.OrdinalIgnoreCase) || s.Contains("Plan summary") ||
                 s.Contains("Source plan") || s.Contains("Source spec") || s.Contains("plan stays approved")));
            // Internal tool chrome and raw JSON are not duplicated.
            Assert.DoesNotContain(VisibleText(window), t => t.Text is { } s &&
                (s.Contains(Tool) || s.Contains("Suggest autonomous", StringComparison.OrdinalIgnoreCase) ||
                 s == Brief || s == "Tool permission requested."));
            Assert.Empty(ArgumentToggles(window));
            Assert.Empty(heading.FindAncestorOfType<ApprovalReviewView>()!.GetVisualDescendants().OfType<ToggleButton>());
            var start = Button(window, "Start autonomous run");
            Assert.Contains("run", start.Classes);
            Assert.Empty(fixture.Decisions);
            Click(window, allow ? start : Button(window, "Not now"));
            Assert.Equal((chat, "tool-1", "prompt-1", allow, fixture.Proof), Assert.Single(fixture.Decisions));
        });

    [AvaloniaFact]
    public Task SourcePathsAndDisclosureAreShownWhenProvided() =>
        WithPrompt("""{"goal":"G","source_plan_path":"efforts/x/plan.md","source_spec_path":"efforts/x/spec.md"}""", false, "Server note.",
            (_, _, window) =>
            {
                Text(window, Heading);
                Text(window, "Source plan");
                Text(window, "efforts/x/plan.md");
                Text(window, "Source spec");
                Text(window, "efforts/x/spec.md");
                Text(window, "Server note.");
            });

    [AvaloniaFact]
    public Task ExtraFieldsArePreservedBehindDisclosure() =>
        WithPrompt("""{"goal":"G","future_field":{"x":[1,"\u0061"]}}""", false, "", (_, _, window) =>
        {
            Text(window, Heading);
            var review = Assert.Single(window.GetVisualDescendants().OfType<ApprovalReviewView>());
            var toggle = Assert.Single(review.GetVisualDescendants().OfType<ToggleButton>());
            Assert.DoesNotContain(VisibleText(window), t => t.Text?.Contains("future_field") == true);
            Click(window, toggle);
            window.UpdateLayout();
            Text(window, "{\n  \"future_field\":{\"x\":[1,\"\\u0061\"]}\n}");
            Assert.Empty(ArgumentToggles(window));
        });

    [AvaloniaTheory]
    [InlineData("{}", false)]
    [InlineData("{\"goal\":\" \"}", false)]
    [InlineData("{\"goal\":\"A\",\"Goal\":\"B\"}", false)]
    [InlineData("{\"goal\":\"A\",\"constraints\":[42]}", false)]
    [InlineData("{\"goal\":\"A\",\"done_when\":\"not a list\"}", false)]
    [InlineData("{\"goal\":\"A\",\"reason\":null}", false)]
    [InlineData("{\"goal\":\"A\\u202e\"}", false)]
    [InlineData("{\"goal\":\"A\"", false)]
    [InlineData("[]", false)]
    [InlineData("{\"goal\":\"A\"}", true)]
    public Task MalformedOrDestructiveKeepsRawFallback(string args, bool destructive) =>
        WithPrompt(args, destructive, "Disclosure.", (fixture, _, window) =>
        {
            Text(window, (destructive ? "Destructive action · " : "") + "Allow Cercano to start autonomous mode?");
            Text(window, "Disclosure.\n" + args);
            Button(window, "Allow once");
            Assert.Empty(window.GetVisualDescendants().OfType<ApprovalReviewView>());
            Assert.Empty(fixture.Decisions);
        });

    private static IEnumerable<ToggleButton> ArgumentToggles(MainWindow window) =>
        window.GetVisualDescendants().OfType<ToggleButton>().Where(t => t.IsEffectivelyVisible &&
            Avalonia.Automation.AutomationProperties.GetName(t) == "Additional request arguments");

    private static IEnumerable<TextBlock> VisibleText(MainWindow window) =>
        window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible);

    private static TextBlock Text(MainWindow window, string text) => Assert.Single(VisibleText(window), t => t.Text == text);

    private static Button Button(MainWindow window, string label) => Assert.Single(
        window.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && Equals(b.Content, label));

    private static void Click(MainWindow window, Control button)
    {
        var center = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window);
        Assert.NotNull(center);
        window.MouseDown(center.Value, MouseButton.Left);
        window.MouseUp(center.Value, MouseButton.Left);
    }

    private static async Task WithPrompt(string args, bool destructive, string disclosure, Action<Fixture, string, MainWindow> check)
    {
        using var fixture = new Fixture(args, destructive, disclosure);
        var model = new WorkspaceViewModel();
        await model.LoadAsync(fixture, "fixture", default);
        var window = new MainWindow { DataContext = model, Width = 1440, Height = 860 };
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

    private sealed class Fixture(string args, bool destructive, string disclosure) : IAgentSession, ITurnSession, IPromptSession
    {
        public string? PinnedConversation => null;
        public ByteString Proof { get; } = ByteString.CopyFrom(new byte[32]);
        public TaskCompletionSource Finish { get; } = new();
        public List<(string Chat, string Tool, string Prompt, bool Allow, ByteString Proof)> Decisions { get; } = [];

        public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            // Mirror the host: the tool call starts before its permission request.
            yield return new() { ToolUseStart = new() { ToolUseId = "tool-1", ToolName = Tool } };
            yield return new() { PermissionRequired = new()
            {
                ToolName = Tool, ArgsJson = args, Disclosure = disclosure, Destructive = destructive,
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
