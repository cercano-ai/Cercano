using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media.TextFormatting;
using Avalonia.VisualTree;
using Wire = global::Agent;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public sealed class ToolDetailWindowTests
{
    [AvaloniaFact]
    public async Task ToolRowChevronExpandsToFullArgsAndResultThenCollapses()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var agent = new ToolDetailSession();
        var model = new WorkspaceViewModel();
        await model.LoadAsync(agent, "fixture", timeout.Token);
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            await OpenChatAsync(window, model, "Tool chat", timeout.Token);
            var transcript = VisibleHistory(window);

            // Collapsed: one chevron per tool row, summary text only.
            var toggle = Assert.Single(window.GetVisualDescendants().OfType<ToggleButton>(),
                b => AutomationProperties.GetName(b) == "Toggle tool detail");
            Assert.Equal("▸", toggle.Content);
            Assert.Contains("Read · 3 lines", RowTexts(transcript)); // compact action text; row.Text stays "read: 3 lines"
            Assert.DoesNotContain(RowTexts(transcript), t => t.Contains("\"path\""));

            Click(window, toggle);
            Assert.Equal("▾", toggle.Content);
            Assert.True(model.Transcript[0].Expanded);
            Assert.Contains(RowTexts(transcript), t => t.Contains("\"path\"") && t.Contains("line one"));

            var detail = Assert.Single(transcript.GetVisualDescendants().OfType<SelectableTextBlock>(), t =>
                t.IsEffectivelyVisible && RenderedText(t)?.Contains("return 42") == true);
            Assert.Equal(Avalonia.Media.TextWrapping.Wrap, detail.TextWrapping);
            Assert.Contains(detail.Inlines!.OfType<Run>(), run => run.Text == "return" && run.Foreground != null);

            if (OperatingSystem.IsMacOS())
            {
                var glyphs = detail.TextLayout.TextLines.SelectMany(line => line.TextRuns).OfType<ShapedTextRun>().ToArray();
                Assert.NotEmpty(glyphs);
                Assert.All(glyphs, run =>
                {
                    Assert.Equal("Menlo", run.GlyphRun.GlyphTypeface.FamilyName);
                    Assert.Equal(13, run.GlyphRun.FontRenderingEmSize);
                });
            }

            // Collapse: back to the summary without refetching.
            Click(window, toggle);
            Assert.Equal("▸", toggle.Content);
            Assert.False(model.Transcript[0].Expanded);
            Assert.Contains("Read · 3 lines", RowTexts(transcript)); // compact action text; row.Text stays "read: 3 lines"
            Assert.DoesNotContain(RowTexts(transcript), t => t.Contains("\"path\""));
            Assert.Equal(1, agent.Calls);
        }
        finally
        {
            timeout.Cancel();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task PreviewHighlightsFetchedSourceAndKeepsRawOutput()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var agent = new ToolDetailSession();
        var model = new WorkspaceViewModel();
        await model.LoadAsync(agent, "fixture", timeout.Token);
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            await OpenChatAsync(window, model, "Tool chat", timeout.Token);
            model.Transcript.Append(new("extra", TranscriptKind.Tool, "read: done") { ToolUseId = "extra" });
            model.ExamineToolGroup(model.Transcript.Display[0]);
            window.UpdateLayout();
            var preview = window.FindControl<ScrollViewer>("ToolPreview")!;
            Assert.True(preview.IsEffectivelyVisible);
            var toggle = preview.GetVisualDescendants().OfType<Button>().First(b =>
                AutomationProperties.GetName(b) == "Toggle call details");
            Click(window, toggle);
            var details = Assert.Single(preview.GetVisualDescendants().OfType<SelectableTextBlock>(), t =>
                t.IsEffectivelyVisible && AutomationProperties.GetName(t) == "Tool call details");
            Assert.Equal(Avalonia.Media.TextWrapping.Wrap, details.TextWrapping);
            Assert.Contains(details.Inlines!.OfType<Run>(), run => run.Text == "return" && run.Foreground != null);
            Assert.Contains("more lines in raw output", RenderedText(details));
            details.SelectionStart = 0;
            details.SelectionEnd = RenderedText(details)!.Length;
            Assert.Equal(RenderedText(details), details.SelectedText);
            Assert.False(model.Transcript[0].Expanded);
            Click(window, Assert.Single(preview.GetVisualDescendants().OfType<Button>(), b =>
                b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Toggle raw output"));
            var raw = Assert.Single(preview.GetVisualDescendants().OfType<SelectableTextBlock>(), t =>
                t.IsEffectivelyVisible && AutomationProperties.GetName(t) == "Raw tool output");
            Assert.Equal(ToolDetailSession.Result, raw.Text);
            Assert.Equal(1, agent.Calls);
        }
        finally
        {
            timeout.Cancel();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ToolRowWithoutToolUseIdRendersNoChevron()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var agent = new ToolDetailSession();
        var model = new WorkspaceViewModel();
        await model.LoadAsync(agent, "fixture", timeout.Token);
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            await OpenChatAsync(window, model, "Plain chat", timeout.Token);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<ToggleButton>(),
                b => AutomationProperties.GetName(b) == "Toggle tool detail");
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(),
                t => RenderedText(t) == "Other history");
        }
        finally
        {
            timeout.Cancel();
            window.Close();
        }
    }

    private static IEnumerable<string> RowTexts(HistoryView view) =>
        view.GetVisualDescendants().OfType<TextBlock>().Select(RenderedText).Where(t => t != null).Cast<string>();

    // Markdown prose renders as inline runs; plain rows keep the Text property.
    private static string? RenderedText(TextBlock text) =>
        text.Inlines is { Count: > 0 } inlines
            ? string.Concat(inlines.OfType<Run>().Select(run => run.Text))
            : text.Text;

    private static async Task OpenChatAsync(MainWindow window, WorkspaceViewModel model, string title, CancellationToken token)
    {
        window.UpdateLayout();
        Click(window, Assert.Single(window.GetVisualDescendants().OfType<Button>(),
            b => b.Content is TextBlock text && text.Text == title));
        Assert.Equal(title, model.Selected?.Title);
        await model.HistoryLoaded.WaitAsync(token);
        window.UpdateLayout();
    }

    private static void Click(MainWindow window, Control control)
    {
        var point = CenterInWindow(window, control);
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        window.UpdateLayout();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
    }

    private static Point CenterInWindow(MainWindow window, Control control)
    {
        Assert.True(control.Bounds.Width > 0 && control.Bounds.Height > 0, $"{control} must be arranged.");
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window);
        Assert.True(point.HasValue, $"{control} must be attached to the window.");
        return point.Value;
    }

    private static HistoryView VisibleHistory(MainWindow window) =>
        Assert.Single(window.GetVisualDescendants().OfType<HistoryView>(), view => view.IsEffectivelyVisible);

    private sealed class ToolDetailSession : IAgentSession, ITurnSession, IToolDetailSession
    {
        public string? PinnedConversation => "tool";
        internal static readonly string Result = "line one\nreturn 42\n" + string.Join('\n', Enumerable.Repeat("# fixture", 12));
        public int Calls { get; private set; }
        public string? LastChat { get; private set; }
        public string? LastToolUseId { get; private set; }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([
                new("tool", "Tool chat", "", ""),
                new("plain", "Plain chat", "", "")
            ]);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield return new(false, [id switch
            {
                "tool" => new Wire.PersistedTurn
                {
                    Id = "tool-turn", Role = "tool", Content = "read: 3 lines",
                    ContentJson = """[{"type":"tool_use","id":"call-1","name":"read","input":{"path":"a.txt"}}]"""
                },
                "plain" => new() { Id = "plain-turn", Role = "assistant", Content = "Other history" },
                _ => throw new ArgumentOutOfRangeException(nameof(id), id, null)
            }]);
        }

        public Task<ToolCallDetail?> ReadToolCallAsync(string chat, string toolUseId, CancellationToken token)
        {
            Calls++;
            LastChat = chat;
            LastToolUseId = toolUseId;
            return Task.FromResult<ToolCallDetail?>(new ToolCallDetail("read", """{"path":"a.py"}""", Result, false, 0));
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();

        public async IAsyncEnumerable<Wire.StreamProcessResponse> SendAsync(string id, string text,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield break;
        }

        public void Dispose() { }
    }
}
