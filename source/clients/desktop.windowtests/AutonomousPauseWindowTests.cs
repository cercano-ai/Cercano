using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.WindowTests;

public sealed class AutonomousPauseWindowTests
{
    private const string Reason = "I need read access to the staging database before I can verify the migration. " +
        "The current credential is rejected, and creating a new one is outside the approved scope. " +
        "Please either grant read access to the existing service account, or confirm that I should finish without the staging check.";

    [AvaloniaFact]
    public async Task PauseUsesErrorStyleWithWrappedReasonAndPulsesUntilResumed()
    {
        using var session = new Session();
        var model = new WorkspaceViewModel();
        await model.LoadAsync(session, "fixture", default);
        var window = new MainWindow { DataContext = model, Width = 1440, Height = 860 };
        Palette.Apply(window, Palette.Names[0]);
        try
        {
            window.Show();
            model.Draft = "Verify the staging migration";
            var turn = model.Send();
            var chat = model.Selected!.Id;
            session.Push(new() { ToolUseStart = new() { ToolUseId = "b", ToolName = "report_autonomous_blocker" } });
            session.Push(new() { ToolUseStop = new() { ToolUseId = "b", ArgsSummary = JsonSerializer.Serialize(new { reason = Reason[..200] + "…" }) } });
            session.Push(new() { ToolExecComplete = new() { ToolUseId = "b", Summary = "Autonomous run paused: blocker recorded (the run stays active). The host will no…" } });
            session.Push(new() { FinalResponse = new() { Output = "The migration is ready, but the staging check has not run." } });
            session.Current.Writer.TryComplete();
            await turn.WaitAsync(TimeSpan.FromSeconds(5));
            await Until(() => Body(window) != null && window.InputPulseRunning);

            var body = Body(window)!;
            Assert.Contains("Next step:", body.Text);
            Assert.Equal(TextWrapping.Wrap, body.TextWrapping);
            Assert.True(body.TextLayout.TextLines.Count > 3);
            Assert.All(body.TextLayout.TextLines, line => Assert.False(line.HasCollapsed));
            var block = body.FindAncestorOfType<TranscriptTemplate>()!;
            var error = ((ISolidColorBrush)window.Resources["Error"]!).Color;
            Assert.Equal(error, Assert.IsAssignableFrom<ISolidColorBrush>(block.BorderBrush).Color);
            Assert.Equal(new Thickness(3, 0, 0, 0), block.BorderThickness);
            var heading = block.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "⚠  Autonomous run paused");
            Assert.Equal(error, Assert.IsAssignableFrom<ISolidColorBrush>(heading.Foreground).Color);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "⚠  Error");
            // The focused window keeps its normal title bar; only the sidebar row calls for attention.
            Assert.True(window.IsActive);
            Assert.DoesNotContain("input-pending", window.FindControl<Grid>("AppHeader")!.Classes);
            Assert.Contains(PulsingRows(window), id => id == chat);
            // The tool call stays available with its own detail toggle.
            Assert.Contains(window.GetVisualDescendants().OfType<TranscriptTemplate>(),
                t => t.GetVisualDescendants().OfType<ToggleButton>().Any());

            var mockups = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "mockups"));
            Directory.CreateDirectory(mockups);
            VisualCaptureTests.Save(window, Path.Combine(mockups, "autonomous-run-paused.png"));

            model.Draft = "Access granted";
            var resumed = model.Send();
            session.Push(new() { FinalResponse = new() { Output = "Continuing." } });
            session.Current.Writer.TryComplete();
            await resumed.WaitAsync(TimeSpan.FromSeconds(5));
            await Until(() => !window.InputPulseRunning);
            Assert.Empty(PulsingRows(window));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task PauseWithItsQuestionIsOneErrorAlertWithCodeAndWorkingLinks()
    {
        const string id = "question-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string command = "cercano keys rotate --staging";
        const string question = "Do not paste the key here. See the [runbook](https://example.com/runbook).\n\n```sh\n" + command + "\n```";
        using var session = new Session();
        var model = new WorkspaceViewModel();
        var opened = new List<Uri>();
        model.MarkdownLinkOpener = uri => { opened.Add(uri); return Task.CompletedTask; };
        await model.LoadAsync(session, "fixture", default);
        var window = new MainWindow { DataContext = model, Width = 1440, Height = 860 };
        Palette.Apply(window, Palette.Names[0]);
        try
        {
            window.Show();
            model.Draft = "Verify the staging migration";
            var turn = model.Send();
            session.Push(new() { ToolUseStart = new() { ToolUseId = "b", ToolName = "report_autonomous_blocker" } });
            session.Push(new() { ToolUseStop = new() { ToolUseId = "b", ArgsSummary = JsonSerializer.Serialize(new { reason = Reason[..200] + "…" }) } });
            session.Push(new() { ToolExecComplete = new() { ToolUseId = "b", Summary = "Autonomous run paused: blocker recorded (the run stays active). The host will no…" } });
            // The pause is already on screen when its question joins it.
            await Until(() => Body(window) != null);
            WorkspaceViewModel.ShowInputQuestions(model.Transcript, [new() { Id = id, Kind = "prose", Question = question }], hasSnapshot: true);
            await Until(() => Headings(window).Contains("ⓘ  Info"));
            session.Push(new() { ToolUseStart = new() { ToolUseId = "q", ToolName = "ask_user" } });
            session.Push(new() { ToolExecComplete = new() { ToolUseId = "q", Summary = $"Question recorded as {id}"[..80] + "…" } });
            session.Push(new() { FinalResponse = new() { Output = "Waiting for the key." } });
            session.Current.Writer.TryComplete();
            await turn.WaitAsync(TimeSpan.FromSeconds(5));
            await Until(() => !Headings(window).Contains("ⓘ  Info") && Texts(window).Any(t => t.StartsWith("Why it paused: " + Reason)));

            var heading = Assert.Single(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "⚠  Autonomous run paused");
            var block = heading.FindAncestorOfType<TranscriptTemplate>()!;
            var error = ((ISolidColorBrush)window.Resources["Error"]!).Color;
            Assert.Equal(error, Assert.IsAssignableFrom<ISolidColorBrush>(block.BorderBrush).Color);
            Assert.Equal(new[] { "Do not paste the key here. See the runbook.", command, "Why it paused: " + Reason,
                "Reply in this chat to resume the run." }, Texts(block));
            Assert.True(window.InputPulseRunning);

            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            var text = block.GetVisualDescendants().OfType<SelectableTextBlock>().First();
            var link = text.TranslatePoint(text.TextLayout.HitTestTextPosition("Do not paste the key here. See the ".Length + 2).Center, window)!.Value;
            Assert.Same(text, window.InputHitTest(link));
            window.MouseMove(link);
            window.MouseDown(link, MouseButton.Left);
            window.MouseUp(link, MouseButton.Left);
            await Until(() => opened.Count != 0);
            Assert.Equal("https://example.com/runbook", Assert.Single(opened).AbsoluteUri);

            var mockups = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "mockups"));
            Directory.CreateDirectory(mockups);
            VisualCaptureTests.Save(window, Path.Combine(mockups, "autonomous-run-paused-question.png"));
        }
        finally { window.Close(); }
    }

    private static string?[] Headings(Window window) => window.GetVisualDescendants().OfType<TextBlock>()
        .Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToArray();

    private static string[] Texts(Visual root) => root.GetVisualDescendants().OfType<SelectableTextBlock>()
        .Where(t => t.IsEffectivelyVisible).Select(t => string.IsNullOrEmpty(t.Text) ? t.Inlines?.Text ?? "" : t.Text).ToArray();

    private static SelectableTextBlock? Body(Window window) => window.GetVisualDescendants().OfType<SelectableTextBlock>()
        .SingleOrDefault(t => t.Text?.StartsWith(Reason, StringComparison.Ordinal) == true);

    private static string[] PulsingRows(Window window) => window.GetVisualDescendants().OfType<Border>()
        .Where(b => b.Classes.Contains("chat-row") && b.Classes.Contains("input-pending"))
        .Select(b => ((SidebarEntry)b.DataContext!).Chat!.Id).ToArray();

    private static async Task Until(Func<bool> ready)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!ready())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), "The expected state was not reached.");
            await Task.Delay(20);
            Dispatcher.UIThread.RunJobs();
        }
    }

    private sealed class Session : IAgentSession, ITurnSession, IToolDetailSession
    {
        public Channel<Wire.StreamProcessResponse> Current { get; private set; } = null!;
        public string? PinnedConversation => null;
        public void Push(Wire.StreamProcessResponse message) => Current.Writer.TryWrite(message);

        public async IAsyncEnumerable<Wire.StreamProcessResponse> SendAsync(string id, string text,
            [EnumeratorCancellation] CancellationToken token)
        {
            Current = Channel.CreateUnbounded<Wire.StreamProcessResponse>();
            await foreach (var message in Current.Reader.ReadAllAsync(token)) yield return message;
        }

        public Task<ToolCallDetail?> ReadToolCallAsync(string chat, string toolUseId, CancellationToken token) =>
            Task.FromResult<ToolCallDetail?>(new("report_autonomous_blocker", JsonSerializer.Serialize(new { reason = Reason }), "", false, 0));

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("other", "Other chat", "", "")]);
        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield break;
        }
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
