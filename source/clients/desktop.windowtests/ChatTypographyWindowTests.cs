using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Approved chat typography: conversational user and assistant prose renders in Avenir Next
// regular at 17 logical px in the main chat, sub-agent Progress and Saved messages. Code,
// inline code, tool rows and labels keep Menlo; window zoom scales the rendered result.
public sealed class ChatTypographyWindowTests(ITestOutputHelper output)
{
    private const string Prose = "Avenir Next";
    private const double ProseSize = 17;

    [AvaloniaFact]
    public void MainChatLiveAndSavedProseUseAvenirNext17AndScaleWithZoom()
    {
        const string markdown = """
            Plain sample with `Inline sample`

            **Bold sample**

            *Italic sample*

            ***Combined sample***

            > Quote sample

            - List sample

            ```
            Fenced sample
            ```
            """;
        var model = new WorkspaceViewModel { Selected = new("fixture", "Typography", "", "") };
        model.Transcript.Append(new("u", TranscriptKind.User, "Live prompt `Live code`"));
        model.Transcript.Append(new("s", TranscriptKind.User, "Saved prompt",
            [new SavedBlock("Saved prompt", "text/plain", null)], (_, _) => { }));
        model.Transcript.Append(new("a", TranscriptKind.Assistant, markdown, null, (_, _) => { }));
        var window = new MainWindow { Width = 1200, Height = 1100, DataContext = model };
        window.Show();
        try
        {
            Settle(window);
            var history = window.FindControl<HistoryView>("MainHistory")!;
            foreach (var text in new[] { "Live prompt", "Saved prompt", "Plain sample", "Quote sample", "List sample" })
                AssertProse(history, text);
            AssertProse(history, "Bold sample", FontWeight.Bold);
            AssertProse(history, "Italic sample", style: FontStyle.Italic);
            AssertProse(history, "Combined sample", FontWeight.Bold, FontStyle.Italic);
            AssertMenlo(history, "Live code", 16);
            AssertMenlo(history, "Inline sample", 16);
            AssertMenlo(history, "Fenced sample", 13);
            AssertLabel(history, "▶ YOU", 12);
            AssertLabel(history, "CERCANO", 15, partial: true); // header splits logo and wordmark

            // Zoom is a window layout transform: the logical size stays 17 and the rendered scale follows.
            typeof(MainWindow).GetMethod("SetZoom", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [150]);
            Settle(window);
            var zoomed = Block(history, "Plain sample");
            AssertProse(history, "Plain sample");
            var scale = zoomed.TransformToVisual(window)!.Value;
            Assert.Equal(1.5, scale.M11, 3);
            Assert.Equal(1.5, scale.M22, 3);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task SubagentProgressAndSavedMessagesUseAvenirNext17ButToolRowsKeepMenlo()
    {
        using var feed = new Feed();
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(feed, "fixture", feed.Lifetime);
        vm.Selected = Assert.Single(vm.Chats);
        await vm.HistoryLoaded;
        var window = new MainWindow { Width = 1200, Height = 900, DataContext = vm };
        window.Show();
        try
        {
            await feed.PublishAsync(new() { Task = new() { ParentId = "parent", TaskId = "t", ChildId = "child", Status = "running",
                Task = "Run the unit tests", SupportsOwnedStop = true } });
            await feed.PublishAsync(new() { SnapshotComplete = true });
            await feed.PublishAsync(Progress(1, "model_response", Response("Progress prose with **Progress bold**")));
            await feed.PublishAsync(Progress(2, "tool_call", JsonSerializer.Serialize(new
            {
                tool_use_id = "call_1", tool_name = "terminal", args = "{\"command\":\"go test ./...\"}"
            })));
            await Until(() => vm.TaskTabs.Length == 1);
            vm.TaskTabs[0].Open();
            Settle(window);
            var history = window.FindControl<HistoryView>("TaskHistory")!;
            Assert.True(history.IsEffectivelyVisible);
            AssertProse(history, "Progress prose with");
            AssertProse(history, "Progress bold", FontWeight.Bold);
            var tool = Assert.Single(Visible<TextBlock>(history), t => t.Text?.StartsWith("Terminal") == true);
            Check("tool row", tool.TextLayout, null, "Menlo", 14);

            await vm.ShowTaskMessages();
            Settle(window);
            AssertProse(history, "Saved task prompt");
            AssertProse(history, "Saved task reply");
            AssertMenlo(history, "saved code", 16);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void MissingPrimaryFaceFallsBackToProportionalNotMenlo()
    {
        Assert.Equal(ChatTypography.PrimaryName, ChatTypography.Prose.FamilyNames[0]);
        Assert.True(ChatTypography.Prose.FamilyNames.Count > 1);
        var missing = new TextBlock
        {
            Text = "Fallback sample", FontSize = ChatTypography.Size,
            FontFamily = new FontFamily("Cercano Missing Face, " + ChatTypography.FallbackNames)
        };
        var window = new Window { Content = missing };
        window.Show();
        try
        {
            Settle(window);
            var run = Assert.Single(Glyphs(missing.TextLayout));
            output.WriteLine($"fallback: {run.GlyphTypeface.FamilyName}/{run.FontRenderingEmSize}");
            Assert.Equal(ChatTypography.Size, run.FontRenderingEmSize);
            Assert.NotEqual("Menlo", run.GlyphTypeface.FamilyName);
            Assert.NotEqual(Prose, run.GlyphTypeface.FamilyName);
        }
        finally { window.Close(); }
    }

    private void AssertProse(Control root, string text, FontWeight weight = FontWeight.Normal, FontStyle style = FontStyle.Normal)
    {
        var block = Block(root, text);
        Assert.Equal(ProseSize, block.FontSize);
        Check(text, block.TextLayout, text, OperatingSystem.IsMacOS() ? Prose : null, ProseSize, weight, style);
    }

    private void AssertMenlo(Control root, string text, double size) =>
        Check(text, Block(root, text).TextLayout, text, "Menlo", size);

    private void AssertLabel(Control root, string text, double size, bool partial = false)
    {
        var labels = Visible<TextBlock>(root).Where(t => partial ? t.Text?.Contains(text) == true : t.Text == text).ToArray();
        Assert.NotEmpty(labels);
        foreach (var label in labels) Check(text, label.TextLayout, null, "Menlo", size);
    }

    private void Check(string surface, TextLayout layout, string? text, string? family, double size,
        FontWeight weight = FontWeight.Normal, FontStyle style = FontStyle.Normal)
    {
        var runs = Glyphs(layout).Where(r => text == null || r.Characters.ToString().Contains(text)).ToArray();
        output.WriteLine($"{surface}: " + string.Join(", ", runs.Select(r =>
            $"{r.GlyphTypeface.FamilyName}/{r.GlyphTypeface.Weight}/{r.GlyphTypeface.Style}/{r.FontRenderingEmSize}").Distinct()));
        Assert.NotEmpty(runs);
        Assert.All(runs, run =>
        {
            Assert.Equal(size, run.FontRenderingEmSize);
            if (!OperatingSystem.IsMacOS() || family == null) return;
            Assert.Equal(family, run.GlyphTypeface.FamilyName);
            if (family != Prose) return;
            Assert.Equal(weight, run.GlyphTypeface.Weight);
            Assert.Equal(style, run.GlyphTypeface.Style);
        });
    }

    private static SelectableTextBlock Block(Control root, string text) =>
        Assert.Single(Visible<SelectableTextBlock>(root), t => Glyphs(t.TextLayout).Any(r => r.Characters.ToString().Contains(text)));

    private static IEnumerable<GlyphRun> Glyphs(TextLayout layout) => layout.TextLines
        .SelectMany(line => line.TextRuns).OfType<ShapedTextRun>().Select(run => run.GlyphRun);

    private static IEnumerable<T> Visible<T>(Control root) where T : Control =>
        root.GetVisualDescendants().OfType<T>().Where(t => t.IsEffectivelyVisible);

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static string Response(string text) => JsonSerializer.Serialize(new
    {
        provider = "ollama", model = "qwen3:14b", blocks = new object[] { new { type = "text", text } }
    });

    private static Agent.TaskSubscriptionEvent Progress(long seq, string kind, string payload) => new()
    {
        Progress = new() { TaskId = "t", ChildId = "child", Sequence = seq, Kind = kind, Iteration = 1, PayloadJson = payload }
    };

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

    private sealed class Feed : IAgentSession, ITurnSession, ITaskFeed, ITaskMessages
    {
        private readonly CancellationTokenSource lifetime = new();
        private readonly Channel<(Agent.TaskSubscriptionEvent Event, TaskCompletionSource Seen)> updates =
            Channel.CreateUnbounded<(Agent.TaskSubscriptionEvent, TaskCompletionSource)>();
        public CancellationToken Lifetime => lifetime.Token;
        public string? PinnedConversation => "parent";

        public async IAsyncEnumerable<Agent.TaskSubscriptionEvent> FollowTasksAsync(string parent,
            IReadOnlyDictionary<string, long> cursors, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            await foreach (var (item, seen) in updates.Reader.ReadAllAsync(token))
            {
                yield return item;
                seen.TrySetResult();
            }
        }

        public async Task PublishAsync(Agent.TaskSubscriptionEvent item)
        {
            var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await updates.Writer.WriteAsync((item, seen));
            for (var i = 0; i < 150 && !seen.Task.IsCompleted; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(20);
            }
            Assert.True(seen.Task.IsCompleted);
            Dispatcher.UIThread.RunJobs();
        }

        public Task<Agent.GetTaskMessagesResponse> ReadTaskMessagesAsync(string parent, string task, string child, CancellationToken token) =>
            Task.FromResult(new Agent.GetTaskMessagesResponse
            {
                Messages =
                {
                    new Agent.TaskMessage { Role = "user", Text = "Saved task prompt" },
                    new Agent.TaskMessage { Role = "assistant", Text = "Saved task reply with `saved code`" }
                }
            });
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("parent", "Parent", "", "")]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) =>
            AsyncEnumerable.Empty<HistoryPage>();
        public IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text, CancellationToken token) =>
            throw new NotSupportedException();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { lifetime.Cancel(); lifetime.Dispose(); }
    }
}
