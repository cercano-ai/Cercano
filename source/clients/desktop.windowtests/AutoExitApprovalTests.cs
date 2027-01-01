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

// auto_exit leaves autonomous mode without marking the run complete (builtins/autonomous.go).
public class AutoExitApprovalTests
{
    private const string Tool = "auto_exit";
    private const string Heading = "Leave autonomous mode?";
    private const string Consequences =
        "Leaving ends this autonomous run without marking it complete. Work done so far is kept. If you choose Stay in autonomous mode, the run continues.";
    private const string Reason =
        "Replace the original full-stop run with the user-requested offline-only run. Preserve the existing work and all native safety checks. This does not mark the integration complete.";
    private static readonly string Args = "{\"reason\":\"" + Reason + "\"}";

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ReasonRendersReadablyAndRoutesExactDecision(bool allow) =>
        WithPrompt(Args, false, "", (fixture, chat, window) =>
        {
            var heading = Text(window, Heading);
            var review = heading.FindAncestorOfType<ApprovalReviewView>();
            Assert.NotNull(review);
            Text(window, "Reason");
            Text(window, Reason);
            Text(window, Consequences);
            Assert.DoesNotContain(VisibleText(window), t => t.Text is { } s &&
                (s.Contains(Tool) || s.Contains("Allow") || s.Contains("{\"reason\"")));
            Assert.Empty(review!.GetVisualDescendants().OfType<ToggleButton>());
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(),
                b => b.IsEffectivelyVisible && (Equals(b.Content, "Allow once") || Equals(b.Content, "Deny")));
            var leave = Button(window, "Leave autonomous mode");
            var stay = Button(window, "Stay in autonomous mode");
            Assert.Empty(fixture.Decisions);
            Click(window, allow ? leave : stay);
            Assert.Equal((chat, "tool-1", "prompt-1", allow, fixture.Proof), Assert.Single(fixture.Decisions));
        });

    [AvaloniaFact]
    public Task NoReasonStillShowsNativePrompt() =>
        WithPrompt("{}", false, "", (_, _, window) =>
        {
            Text(window, Heading);
            Text(window, Consequences);
            Assert.DoesNotContain(VisibleText(window), t => t.Text == "Reason");
            Button(window, "Leave autonomous mode");
            Button(window, "Stay in autonomous mode");
        });

    [AvaloniaFact]
    public Task ExtraFieldsArePreservedBehindDisclosure() =>
        WithPrompt("""{"reason":"R","future_field":{"x":[1,"\u0061"]}}""", false, "", (_, _, window) =>
        {
            Text(window, Heading);
            var review = Assert.Single(window.GetVisualDescendants().OfType<ApprovalReviewView>());
            var toggle = Assert.Single(review.GetVisualDescendants().OfType<ToggleButton>());
            Assert.DoesNotContain(VisibleText(window), t => t.Text?.Contains("future_field") == true);
            Click(window, toggle);
            window.UpdateLayout();
            Text(window, "{\n  \"future_field\":{\"x\":[1,\"\\u0061\"]}\n}");
        });

    [AvaloniaTheory]
    [InlineData("{\"reason\":\" \"}", false)]
    [InlineData("{\"reason\":null}", false)]
    [InlineData("{\"reason\":42}", false)]
    [InlineData("{\"reason\":\"A\",\"Reason\":\"B\"}", false)]
    [InlineData("{\"Reason\":\"A\"}", false)]
    [InlineData("{\"reason\":\"A\\u202e\"}", false)]
    [InlineData("{\"reason\":\"A…\"}", false)]
    [InlineData("{\"reason\":\"A\"", false)]
    [InlineData("[]", false)]
    [InlineData("{\"reason\":\"A\"}", true)]
    public Task UnrepresentableOrDestructiveKeepsRawFallback(string args, bool destructive) =>
        WithPrompt(args, destructive, "Disclosure.", (fixture, _, window) =>
        {
            Text(window, (destructive ? "Destructive action · " : "") + "Allow Cercano to leave autonomous mode?");
            Text(window, "Disclosure.\n" + args);
            Button(window, "Allow once");
            Assert.Empty(window.GetVisualDescendants().OfType<ApprovalReviewView>());
            Assert.Empty(fixture.Decisions);
        });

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
