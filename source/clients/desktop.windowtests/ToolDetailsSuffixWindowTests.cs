using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Wire = global::Agent;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// A tool call whose JSON args carry no salient key must not render a noninteractive " · details" suffix.
public sealed class ToolDetailsSuffixWindowTests
{
    [AvaloniaFact]
    public async Task TaskWaitRowShowsNameWithoutDetailsSuffixAndCaretStillToggles()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var agent = new Session();
        var model = new WorkspaceViewModel();
        await model.LoadAsync(agent, "fixture", timeout.Token);
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            window.UpdateLayout();
            Click(window, Assert.Single(window.GetVisualDescendants().OfType<Button>(),
                b => b.Content is TextBlock text && text.Text == "Wait chat"));
            await model.HistoryLoaded.WaitAsync(timeout.Token);
            window.UpdateLayout();
            var transcript = Assert.Single(window.GetVisualDescendants().OfType<HistoryView>(), v => v.IsEffectivelyVisible);

            Assert.Contains("Task wait", Texts(transcript));
            Assert.DoesNotContain(Texts(transcript), t => t.Contains("· details"));

            var toggle = Assert.Single(window.GetVisualDescendants().OfType<ToggleButton>(),
                b => AutomationProperties.GetName(b) == "Toggle tool detail");
            Assert.True(toggle.Focusable);
            Assert.Equal("▸", toggle.Content);
            Click(window, toggle);
            Assert.Equal("▾", toggle.Content);
            Assert.True(model.Transcript[0].Expanded);
            Assert.Contains(Texts(transcript), t => t.Contains("task_id") && t.Contains("finished"));
            Click(window, toggle);
            Assert.Equal("▸", toggle.Content);
            Assert.False(model.Transcript[0].Expanded);
            Assert.Contains("Task wait", Texts(transcript));
            Assert.Equal(1, agent.Calls);
        }
        finally
        {
            timeout.Cancel();
            window.Close();
        }
    }

    private static IEnumerable<string> Texts(HistoryView view) =>
        view.GetVisualDescendants().OfType<TextBlock>()
            .Select(t => t.Inlines is { Count: > 0 } inlines ? string.Concat(inlines.OfType<Run>().Select(r => r.Text)) : t.Text)
            .Where(t => t != null).Cast<string>();

    private static void Click(MainWindow window, Control control)
    {
        Assert.True(control.Bounds.Width > 0 && control.Bounds.Height > 0, $"{control} must be arranged.");
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        window.UpdateLayout();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
    }

    private sealed class Session : IAgentSession, ITurnSession, IToolDetailSession
    {
        public string? PinnedConversation => "wait";
        public int Calls { get; private set; }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("wait", "Wait chat", "", "")]);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield return new(false, [new Wire.PersistedTurn
            {
                Id = "wait-turn", Role = "tool", Content = """task_wait: {"task_id":"t-1","timeout_seconds":30}""",
                ContentJson = """[{"type":"tool_use","id":"call-1","name":"task_wait","input":{"task_id":"t-1","timeout_seconds":30}}]"""
            }]);
        }

        public Task<ToolCallDetail?> ReadToolCallAsync(string chat, string toolUseId, CancellationToken token)
        {
            Calls++;
            return Task.FromResult<ToolCallDetail?>(new ToolCallDetail("task_wait",
                """{"task_id":"t-1","timeout_seconds":30}""", "task t-1 finished", false, 0));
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
