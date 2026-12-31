using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// ask_user questions render as Info callouts. Their Markdown links must use the
// same safe transcript link routing and in-app preview as assistant replies,
// without answering, closing or otherwise changing the pending question.
public sealed class InfoQuestionLinkWindowTests
{
    private const string Label = "project organization specification";
    private const string SpecPath = "efforts/named-projects-and-organizer/spec.md";
    private const string Question = $"Before I start, please review the [{Label}]({SpecPath}). Should I proceed?";
    private const string QuestionId = "organizer";

    [AvaloniaFact]
    public Task QuestionCalloutLinkOpensInAppPreviewAndKeepsQuestionPending() => WithQuestion(async (window, model, token) =>
    {
        var row = Assert.IsType<TranscriptRow>(model.Transcript.Find("q:" + QuestionId));
        var text = row.Text;
        var block = Text(window, $"Before I start, please review the {Label}. Should I proceed?");
        var plain = Glyph(window, block, 2);
        var link = Glyph(window, block, "Before I start, please review the ".Length + 4);

        window.MouseMove(plain);
        Assert.Null(ToolTip.GetTip(block));
        window.MouseDown(plain, MouseButton.Left);
        window.MouseUp(plain, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(model.PreviewTabs);

        window.MouseMove(link);
        Assert.Equal(SpecPath, ToolTip.GetTip(block));
        Assert.Equal("Hand", block.Cursor?.ToString());
        window.MouseDown(link, MouseButton.Left);
        Assert.Empty(model.PreviewTabs); // opens on release, not press
        window.MouseUp(link, MouseButton.Left);
        await ExpectPreview(model, "spec.md", token);
        Assert.True(model.ShowingDocumentPreview);
        Assert.Contains("Fixture organizer spec", model.PreviewDocument!.Document.Text);

        // The question is untouched: same row, same text, still pending, no reply drafted.
        Assert.Same(row, model.Transcript.Find("q:" + QuestionId));
        Assert.Equal(text, row.Text);
        Assert.Equal(1, model.Transcript.Count);
        Assert.Equal("", model.Draft ?? "");

        // The in-app preview is keyboard reachable: the document surface takes focus
        // and Enter expands it like any transcript-opened document.
        var document = window.FindControl<Control>("DocumentPreview")!;
        Assert.True(document.IsEffectivelyVisible);
        Assert.True(document.Focus());
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Settle(window);
        Assert.Single(model.PreviewTabs);
        Assert.Equal(text, row.Text);
    });

    [AvaloniaFact]
    public Task LinkStillOpensAfterRefreshAndAfterQuestionCloses() => WithQuestion(async (window, model, token) =>
    {
        var request = Request();
        // Repeated snapshots (live updates, resumed attachments) rebuild the callout in place.
        WorkspaceViewModel.ShowInputQuestions(model.Transcript, [request], hasSnapshot: true);
        Settle(window);
        WorkspaceViewModel.ShowInputQuestions(model.Transcript, [], hasSnapshot: true);
        Settle(window);
        var row = Assert.Single(Enumerable.Range(0, model.Transcript.Count).Select(i => model.Transcript[i]));
        Assert.EndsWith("*Question no longer pending.*", row.Text);
        var block = Text(window, $"Before I start, please review the {Label}. Should I proceed?");
        var link = Glyph(window, block, "Before I start, please review the ".Length + 4);
        window.MouseMove(link);
        window.MouseDown(link, MouseButton.Left);
        window.MouseUp(link, MouseButton.Left);
        await ExpectPreview(model, "spec.md", token);
        Assert.Equal(1, model.Transcript.Count);
    });

    [AvaloniaFact]
    public Task UnsafeQuestionLinkNeverOpens() => WithQuestion(async (window, model, token) =>
    {
        var opened = new List<Uri>();
        model.MarkdownLinkOpener = uri => { opened.Add(uri); return Task.CompletedTask; };
        WorkspaceViewModel.ShowInputQuestions(model.Transcript, [Request("[run](javascript:alert(1)) ok?")], hasSnapshot: true);
        Settle(window);
        var block = Text(window, "run ok?");
        var link = Glyph(window, block, 1);
        window.MouseMove(link);
        window.MouseDown(link, MouseButton.Left);
        window.MouseUp(link, MouseButton.Left);
        for (int i = 0; i < 5; i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(10, token); }
        Assert.Empty(model.PreviewTabs);
        Assert.Empty(opened);
    }, questionId: "unsafe");

    private static global::Agent.InputRequest Request(string question = Question) =>
        new() { Id = QuestionId, Kind = "prose", Question = question };

    private static async Task WithQuestion(Func<MainWindow, WorkspaceViewModel, CancellationToken, Task> test,
        string questionId = QuestionId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var folder = PhysicalPath(Directory.CreateTempSubdirectory("cercano-question-link-").FullName);
        Directory.CreateDirectory(Path.Combine(folder, "efforts/named-projects-and-organizer"));
        File.WriteAllText(Path.Combine(folder, SpecPath), "# Fixture organizer spec\n\nProjects body.");
        using var session = new Session();
        var model = new WorkspaceViewModel();
        await model.LoadAsync(session, "fixture", timeout.Token);
        var window = new MainWindow { Width = 1100, Height = 740, DataContext = model };
        window.Show();
        try
        {
            model.Selected = Session.Chat;
            await model.HistoryLoaded.WaitAsync(timeout.Token);
            model.Transcript.DevWorkDir = folder;
            if (questionId == QuestionId)
                WorkspaceViewModel.ShowInputQuestions(model.Transcript, [Request()], hasSnapshot: true);
            Settle(window);
            await test(window, model, timeout.Token);
        }
        finally
        {
            window.Close();
            Directory.Delete(folder, recursive: true);
        }
    }

    private static string PhysicalPath(string path)
    {
        if (OperatingSystem.IsWindows()) return path;
        var root = Path.GetPathRoot(path)!;
        return path[root.Length..].Split(Path.DirectorySeparatorChar).Aggregate(root, (parent, name) =>
        {
            var directory = new DirectoryInfo(Path.Combine(parent, name));
            return directory.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? directory.FullName;
        });
    }

    private static SelectableTextBlock Text(Window window, string value) =>
        Assert.Single(window.GetVisualDescendants().OfType<SelectableTextBlock>(),
            b => b.Inlines?.Text == value && b.IsEffectivelyVisible);

    // Probes real hit testing: the window must route the point to the callout's text block.
    private static Point Glyph(Window window, SelectableTextBlock block, int offset)
    {
        var point = block.TranslatePoint(block.TextLayout.HitTestTextPosition(offset).Center, window)!.Value;
        Assert.Same(block, window.InputHitTest(point));
        return point;
    }

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
    }

    private static async Task ExpectPreview(WorkspaceViewModel model, string fileName, CancellationToken token)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            while (model.PreviewTabs.Count == 0)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10, wait.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        var preview = Assert.Single(model.PreviewTabs);
        Assert.True(preview.Active);
        Assert.Contains(fileName, preview.Name, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class Session : IAgentSession
    {
        internal static readonly ChatSummary Chat = new("question-links", "Question link fixture", "", "");

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([Chat]);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield return new(false, []);
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
