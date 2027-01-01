using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Google.Protobuf;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.WindowTests;

public sealed class NewChatWindowTests
{
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";

    [AvaloniaTheory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task DisclosureAndChoicesFitThenConfirmationOpensTheChild(bool git, bool narrow)
    {
        using var fixture = new Fixture(git ? Worktree() : Shared());
        await WithWindow(fixture, narrow, window =>
        {
            var model = (WorkspaceViewModel)window.DataContext!;
            var parent = model.Selected!.Id;
            var offer = window.GetVisualDescendants().OfType<StackPanel>().Single(p => p.Name == "NewChatOffer");
            Assert.True(offer.IsEffectivelyVisible);
            var shown = string.Join("\n", offer.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text));
            Assert.Contains(fixture.Offer!.WorkDir, shown);
            Assert.Contains(git ? Commit : "shares this chat's folder", shown);
            Assert.Equal(git, shown.Contains("uncommitted changes"));
            foreach (var label in new[] { "Not now", "Execute in new chat", "Start autonomous run" }) AssertInside(window, Button(window, label));
            AssertInside(window, offer);
            Capture(window, $"offer-{(git ? "git" : "shared")}-{(narrow ? "narrow" : "wide")}");

            Click(window, Button(window, "Execute in new chat"));
            Settle(window);
            Assert.Equal(1, fixture.Accepted);
            Assert.Equal(0, fixture.Decided);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && Equals(b.Content, "Start autonomous run"));
            Assert.Equal(parent, model.Selected!.Id);
            var open = Button(window, "Open new chat");
            AssertInside(window, open);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == "Working");
            Capture(window, $"started-{(git ? "git" : "shared")}-{(narrow ? "narrow" : "wide")}");
            Click(window, open);
            Settle(window);
            Assert.Equal("child", model.Selected!.Id);
        });
    }

    [AvaloniaFact]
    public async Task WithoutAnOfferTheOrdinaryChoicesAreUnchanged()
    {
        using var fixture = new Fixture(null);
        await WithWindow(fixture, false, window =>
        {
            Button(window, "Not now");
            Button(window, "Start autonomous run");
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && Equals(b.Content, "Execute in new chat"));
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<StackPanel>(), p => p.Name == "NewChatOffer" && p.IsEffectivelyVisible);
        });
    }

    private static Wire.ExecuteInNewChatOffer Worktree() => new()
    {
        Destination = Wire.NewChatDestinationKind.ManagedWorktree, Title = "Config migration",
        WorkDir = Path.GetFullPath("/work/client/project-config-migration"), Branch = "feat/config-migration", Commit = Commit,
        PlanPath = "efforts/config-migration/plan.md", SpecPath = "efforts/config-migration/spec.md", SourceHasUncommittedChanges = true
    };

    private static Wire.ExecuteInNewChatOffer Shared() => new()
    {
        Destination = Wire.NewChatDestinationKind.SharedFolder, Title = "Config migration", WorkDir = Path.GetFullPath("/work/client/project"),
        PlanPath = "efforts/config-migration/plan.md", SpecPath = "efforts/config-migration/spec.md"
    };

    private static async Task WithWindow(Fixture fixture, bool narrow, Action<MainWindow> check)
    {
        var model = new WorkspaceViewModel();
        await model.LoadAsync(fixture, "fixture", default);
        var window = new MainWindow { DataContext = model, Width = 1440, Height = 860 };
        if (narrow) (window.Width, window.Height) = (window.MinWidth, window.MinHeight);
        window.Show();
        try
        {
            model.Draft = "Plan the migration";
            var turn = model.Send();
            Settle(window);
            try { check(window); }
            finally
            {
                fixture.End.SetResult();
                await turn;
            }
        }
        finally { window.Close(); }
    }

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static Button Button(Window window, string label) => Assert.Single(
        window.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && Equals(b.Content, label));

    private static void AssertInside(Window window, Control control)
    {
        var origin = control.TranslatePoint(default, window)!.Value;
        Assert.InRange(origin.X, 0, window.Bounds.Width - control.Bounds.Width);
        Assert.InRange(origin.Y, 0, window.Bounds.Height - control.Bounds.Height);
    }

    private static void Click(Window window, Control control)
    {
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
    }

    private static void Capture(Window window, string name)
    {
        if (Environment.GetEnvironmentVariable("CERCANO_CAPTURE_VISUALS") != "1") return;
        using var frame = window.CaptureRenderedFrame();
        frame!.Save($"/tmp/cercano-new-chat-{name}.png", Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
    }

    private sealed class Fixture(Wire.ExecuteInNewChatOffer? offer) : IAgentSession, ITurnSession, IPromptSession, INewChatSession
    {
        public Wire.ExecuteInNewChatOffer? Offer => offer;
        public string? PinnedConversation => "pinned";
        public TaskCompletionSource End { get; } = new();
        public int Accepted { get; private set; }
        public int Decided { get; private set; }

        public async IAsyncEnumerable<Wire.StreamProcessResponse> SendAsync(string id, string text, [EnumeratorCancellation] CancellationToken token)
        {
            yield return new() { PermissionRequired = new()
            {
                ToolName = "request_autonomous_execution", ToolUseId = "tool", InputRequestId = "prompt", SupportsExactDecision = true,
                DecisionProof = ByteString.CopyFrom(new byte[32]), NewChatOffer = offer,
                ArgsJson = """{"summary":"Stage the migration safely.","goal":"Migrate the configuration loader.","done_when":["Compatibility tests pass."]}"""
            }};
            await End.Task.WaitAsync(token);
            yield return new() { FinalResponse = new() };
        }

        public Task<bool> DecideAsync(string chat, string tool, string prompt, bool allow, ByteString proof, CancellationToken token)
        {
            Decided++;
            return Task.FromResult(true);
        }

        public Task<Wire.ExecuteInNewChatResponse> ExecuteInNewChatAsync(string chat, string tool, string prompt, ByteString proof,
            Wire.NewChatDestinationKind destination, CancellationToken token)
        {
            Accepted++;
            return Task.FromResult(new Wire.ExecuteInNewChatResponse { Ok = true, NewConversationId = "child", Destination = offer });
        }

        public async IAsyncEnumerable<Wire.StreamProcessResponse> WatchChatAsync(string chat, Wire.StreamProcessResponse? after,
            [EnumeratorCancellation] CancellationToken token)
        {
            await End.Task.WaitAsync(token);
            yield break;
        }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ChatSummary>>([]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => AsyncEnumerable.Empty<HistoryPage>();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
