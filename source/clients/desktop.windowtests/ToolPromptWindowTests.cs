using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Google.Protobuf;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public class ToolPromptWindowTests
{
    private const string Reason = "We should decide how to stage the compatibility checks and roll out the migration before changing the current configuration loader.";
    private const string Args = "{ \"reason\": \"" + Reason + "\", \"effort\": \"config-migration\" }";
    private const string Disclosure = "Synthetic permission disclosure.";

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task CompletePlanRequestShowsScopedApprovalAndExactDetails(bool allow) =>
        WithPrompt("suggest_plan", Args, false, (fixture, chat, window) =>
        {
            var heading = Text(window, "Enter plan mode?");
            var reason = Text(window, Reason);
            Assert.NotEqual(heading.FontFamily, reason.FontFamily);
            Assert.Equal(TextWrapping.Wrap, reason.TextWrapping);
            Assert.InRange(reason.Bounds.Width, 1, 520);
            Assert.True(reason.Bounds.Height > reason.FontSize * 1.5);
            Text(window, "Effort: config-migration");
            Text(window, "Draft the spec and plan only. Implementation needs separate approval.");
            Text(window, Disclosure);
            Assert.DoesNotContain(VisibleText(window), t => t.Text == Args);
            var approve = Button(window, "Enter plan mode");
            Assert.False(approve.IsDefault);
            Assert.Empty(fixture.Decisions);

            var details = Assert.Single(window.GetVisualDescendants().OfType<Expander>(),
                x => x.IsEffectivelyVisible && Equals(x.Header, "Exact request details"));
            Assert.False(details.IsExpanded);
            details.IsExpanded = true;
            window.UpdateLayout();
            Text(window, "suggest_plan");
            Assert.IsType<SelectableTextBlock>(Text(window, Args));
            Assert.Empty(fixture.Decisions);

            var action = allow ? approve : Button(window, "Deny");
            var staleCommand = Assert.IsAssignableFrom<System.Windows.Input.ICommand>(action.Command);
            var center = action.TranslatePoint(new Point(action.Bounds.Width / 2, action.Bounds.Height / 2), window);
            Assert.NotNull(center);
            window.MouseDown(center.Value, MouseButton.Left);
            window.MouseUp(center.Value, MouseButton.Left);
            Assert.Equal((chat, "tool-1", "prompt-1", allow, fixture.Proof), Assert.Single(fixture.Decisions));
            staleCommand.Execute(null);
            Assert.Single(fixture.Decisions);
        });

    [AvaloniaFact]
    public Task PlanRequestMayOmitEffort() => WithPrompt("suggest_plan", "{\"reason\":\"Requested a plan\"}", false,
        (fixture, _, window) =>
        {
            Text(window, "Enter plan mode?");
            Text(window, "Requested a plan");
            Assert.DoesNotContain(VisibleText(window), t => t.Text?.StartsWith("Effort:") == true);
            Assert.Empty(fixture.Decisions);
        });

    [AvaloniaTheory]
    [InlineData("suggest_plan", "opaque prompt", false)]
    [InlineData("suggest_plan", "{\"reason\":\"valid prefix\"", false)]
    [InlineData("suggest_plan", "[]", false)]
    [InlineData("suggest_plan", "{\"effort\":\"config-migration\"}", false)]
    [InlineData("suggest_plan", "{\"reason\":\" \"}", false)]
    [InlineData("suggest_plan", "{\"reason\":null}", false)]
    [InlineData("suggest_plan", "{\"reason\":\"\\uD800\"}", false)]
    [InlineData("suggest_plan", "{\"reason\":\"plan\",\"effort\":42}", false)]
    [InlineData("suggest_plan", "{\"reason\":\"plan\",\"effort\":\"../other\"}", false)]
    [InlineData("suggest_plan", "{\"reason\":\"plan\",\"Reason\":\"other\"}", false)]
    [InlineData("suggest_plan", "{\"reason\":\"plan\",\"reason\":\"other\"}", false)]
    [InlineData("suggest_plan", Args, true)]
    [InlineData("other_tool", Args, false)]
    public Task OtherRequestsKeepFullDetailsVisible(string tool, string args, bool destructive) =>
        WithPrompt(tool, args, destructive, (fixture, _, window) =>
        {
            var risk = destructive ? "Destructive action · " : "";
            Text(window, $"{risk}Allow {tool} once?");
            Assert.IsType<SelectableTextBlock>(Text(window, Disclosure + "\n" + args));
            Assert.False(Button(window, "Allow once").IsDefault);
            Button(window, "Deny");
            Assert.DoesNotContain(VisibleText(window), t => t.Text == "Enter plan mode?");
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Expander>(), e => e.IsEffectivelyVisible);
            Assert.Empty(fixture.Decisions);
        });

    private static IEnumerable<TextBlock> VisibleText(MainWindow window) =>
        window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible);

    private static TextBlock Text(MainWindow window, string text) => Assert.Single(VisibleText(window), t => t.Text == text);

    private static Button Button(MainWindow window, string label) => Assert.Single(
        window.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && Equals(b.Content, label));

    private static async Task WithPrompt(string tool, string args, bool destructive, Action<Fixture, string, MainWindow> check)
    {
        using var fixture = new Fixture(tool, args, destructive);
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

    private sealed class Fixture(string tool, string args, bool destructive) : IAgentSession, ITurnSession, IPromptSession
    {
        public string? PinnedConversation => null;
        public ByteString Proof { get; } = ByteString.CopyFrom(new byte[32]);
        public TaskCompletionSource Finish { get; } = new();
        public List<(string Chat, string Tool, string Prompt, bool Allow, ByteString Proof)> Decisions { get; } = [];

        public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            yield return new() { PermissionRequired = new()
            {
                ToolName = tool, ArgsJson = args, Disclosure = Disclosure, Destructive = destructive,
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
