using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Cercano.Desktop.TestFixtures;
using Google.Protobuf;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public sealed class ApprovalReviewLinkWindowTests
{
    private const string PlanArgs = """{"summary":"Stage it.","effort":"demo","spec_path":"efforts/demo/spec.md","plan_path":"efforts/demo/plan.md"}""";
    private const string AutonomousArgs = """{"summary":"Stage it.","effort":"demo","spec_path":"efforts/demo/spec.md","plan_path":"efforts/demo/plan.md","goal":"Ship it."}""";

    [AvaloniaTheory]
    [InlineData("request_plan_approval", PlanArgs)]
    [InlineData("request_autonomous_execution", AutonomousArgs)]
    public Task ClickingPlanLinkPreviewsRepoDocumentWithoutAnswering(string tool, string args) =>
        WithPrompt(tool, args, async (fixture, model, window, repo) =>
        {
            var link = Link(window, "Open plan preview");
            Click(window, link);
            await Settle(window);
            var tab = Assert.Single(model.PreviewTabs);
            Assert.True(tab.IsDocument);
            Assert.Equal("efforts/demo/plan.md", model.PreviewDocument!.Document.Path);
            Assert.Equal("# Plan", model.PreviewDocument.Document.Text);
            Assert.Empty(fixture.Decisions);
            Assert.NotNull(model.CurrentPrompt);
            Assert.Single(window.GetVisualDescendants().OfType<ApprovalReviewView>());
        });

    [AvaloniaFact]
    public Task KeyboardActivatesSpecLinkFromNestedWorkDir() =>
        WithPrompt("request_plan_approval", PlanArgs, async (fixture, model, window, repo) =>
        {
            // The server resolves planning docs from the git worktree root, not the nested WorkDir.
            var nested = Directory.CreateDirectory(Path.Combine(repo, "source", "app")).FullName;
            model.Transcript.DevWorkDir = nested;
            var link = Link(window, "Open spec preview");
            Assert.True(link.Focusable);
            Assert.True(link.Focus(NavigationMethod.Tab));
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
            window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
            await Settle(window);
            Assert.Equal("efforts/demo/spec.md", model.PreviewDocument!.Document.Path);
            Assert.Empty(fixture.Decisions);
            Assert.NotNull(model.CurrentPrompt);
        });

    [AvaloniaFact]
    public Task MissingDocumentReportsUnavailableInline() =>
        WithPrompt("request_plan_approval", PlanArgs, async (fixture, model, window, repo) =>
        {
            File.Delete(Path.Combine(repo, "efforts", "demo", "plan.md"));
            Click(window, Link(window, "Open plan preview"));
            await Settle(window);
            Assert.Empty(model.PreviewTabs);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(),
                t => t.IsEffectivelyVisible && t.Text?.StartsWith("Plan preview unavailable", StringComparison.Ordinal) == true);
            Assert.Empty(fixture.Decisions);
            Assert.NotNull(model.CurrentPrompt);
        });

    [AvaloniaFact]
    public Task WorkspaceWithoutExplicitFolderIsUnavailable() =>
        WithPrompt("request_plan_approval", PlanArgs, async (_, model, window, _) =>
        {
            model.Transcript.DevWorkDir = "";
            Click(window, Link(window, "Open spec preview"));
            await Settle(window);
            Assert.Empty(model.PreviewTabs);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(),
                t => t.IsEffectivelyVisible && t.Text?.StartsWith("Spec preview unavailable", StringComparison.Ordinal) == true);
        });

    [AvaloniaFact]
    public Task UnsafePathsHaveNoLinkAndSayPreviewIsUnavailable() =>
        WithPrompt("request_autonomous_execution",
            """{"spec_path":"/etc/passwd","plan_path":"efforts/../../x.md","goal":"Ship it."}""",
            (_, _, window, _) =>
            {
                Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(),
                    b => AutomationProperties.GetName(b)?.StartsWith("Open", StringComparison.Ordinal) == true &&
                        AutomationProperties.GetName(b)!.EndsWith("preview", StringComparison.Ordinal));
                Assert.Equal(2, window.GetVisualDescendants().OfType<TextBlock>()
                    .Count(t => t.IsEffectivelyVisible && t.Text == "Preview unavailable for this path."));
                return Task.CompletedTask;
            });

    [AvaloniaFact]
    public Task StaleLinkAfterChatSwitchDoesNothing() =>
        WithPrompt("request_plan_approval", PlanArgs, async (_, model, window, _) =>
        {
            var view = Assert.Single(window.GetVisualDescendants().OfType<ApprovalReviewView>());
            var prompt = view.Prompt;
            var origin = model.Selected;
            model.Selected = new("another-chat", "Another chat", "", "");
            window.UpdateLayout();
            Assert.Equal(ApprovalLinkOutcome.Ignored, await model.OpenApprovalDocumentAsync(prompt, "efforts/demo/plan.md"));
            Assert.Empty(model.PreviewTabs);
            model.Selected = origin;
        });

    private static Button Link(MainWindow window, string name) => Assert.Single(
        window.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == name);

    private static void Click(MainWindow window, Control button)
    {
        var center = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
        window.MouseDown(center, MouseButton.Left);
        window.MouseUp(center, MouseButton.Left);
    }

    private static async Task Settle(Window window)
    {
        for (var i = 0; i < 50; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
        window.UpdateLayout();
    }

    private static async Task WithPrompt(string tool, string args,
        Func<Fixture, WorkspaceViewModel, MainWindow, string, Task> check)
    {
        var folder = WorkspaceTestFolder.Create("cercano-approval-link-");
        try
        {
            var repo = folder.FullName;
            Directory.CreateDirectory(Path.Combine(repo, ".git"));
            Directory.CreateDirectory(Path.Combine(repo, "efforts", "demo"));
            File.WriteAllText(Path.Combine(repo, "efforts", "demo", "plan.md"), "# Plan");
            File.WriteAllText(Path.Combine(repo, "efforts", "demo", "spec.md"), "# Spec");
            using var fixture = new Fixture(tool, args);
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
                    model.Transcript.DevWorkDir = repo;
                    await check(fixture, model, window, repo);
                }
                finally
                {
                    fixture.Finish.SetResult();
                    await turn;
                }
            }
            finally { window.Close(); }
        }
        finally { folder.Delete(recursive: true); }
    }

    private sealed class Fixture(string tool, string args) : IAgentSession, ITurnSession, IPromptSession
    {
        public string? PinnedConversation => null;
        public ByteString Proof { get; } = ByteString.CopyFrom(new byte[32]);
        public TaskCompletionSource Finish { get; } = new();
        public List<bool> Decisions { get; } = [];

        public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            yield return new() { ToolUseStart = new() { ToolUseId = "tool-1", ToolName = tool } };
            yield return new() { PermissionRequired = new()
            {
                ToolName = tool, ArgsJson = args, ToolUseId = "tool-1", InputRequestId = "prompt-1",
                SupportsExactDecision = true, DecisionProof = Proof
            }};
            await Finish.Task.WaitAsync(token);
            yield return new() { FinalResponse = new() };
        }

        public Task<bool> DecideAsync(string chat, string tool, string prompt, bool allow, ByteString proof, CancellationToken token)
        {
            Decisions.Add(allow);
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ChatSummary>>([]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => AsyncEnumerable.Empty<HistoryPage>();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
