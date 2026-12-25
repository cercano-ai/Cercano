using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.VisualTree;
using Cercano.Desktop;
using Xunit;

namespace Cercano.Desktop.WindowTests;

/// <summary>
/// Live end-to-end markdown verification: streams a real reply from the running
/// local model and asserts the transcript renders it as styled Markdown blocks.
/// Opt-in: set CERCANO_TEST_LIVE_SELECTION to a pinned selection file on a host
/// with a running model, with CERCANO_DISABLE_CREDENTIALS=1. The test acquires
/// a FRESH conversation on that host, so no existing chat is modified.
/// </summary>
public class LiveMarkdownTests
{
    public static bool LiveEnabled =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CERCANO_TEST_LIVE_SELECTION"));

    [AvaloniaFact(Skip = "Set CERCANO_TEST_LIVE_SELECTION to a live pinned selection.", SkipUnless = nameof(LiveEnabled))]
    public async Task AssistantMarkdownRendersFromALiveStreamingReply()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = timeout.Token;
        var session = await AgentSession.AttachPinnedAsync(
            Environment.GetEnvironmentVariable("CERCANO_TEST_LIVE_SELECTION")!, token);
        AgentSession? fresh = null;
        Window? window = null;
        try
        {
            fresh = await session.AcquireFreshAsync(token);
            var vm = new WorkspaceViewModel();
            await vm.LoadAsync(fresh, fresh.Address, token);
            await vm.HistoryLoaded;
            Assert.Equal(fresh.PinnedConversation, vm.Selected?.Id);

            const string prompt =
                "Do not use tools. Reply with exactly this text and nothing else:\n" +
                "# Result\n\n**Done** with `code`\n\n- one\n- two";
            vm.Draft = prompt;
            Assert.True(vm.CanSend, vm.Status);
            var rows = vm.Transcript;

            window = new Window { Width = 900, Height = 900 };
            var control = new TranscriptControl(vm.Transcript) { Width = 860, Height = 860 };
            window.Content = new ScrollViewer { Content = control };
            Palette.Apply(window, "cr4k3r_j4x");
            window.Show();
            window.UpdateLayout();

            await vm.Send();
            window.UpdateLayout();

            Assert.True(rows.TextUpdates > 0, "expected streaming token deltas");
            var reply = Enumerable.Range(0, rows.Count).Select(i => rows[i])
                .Single(r => r.Kind == TranscriptKind.Assistant);
            Assert.Contains("Result", reply.Text);

            // Runs are inline text elements, not visuals; walk them from the
            // realized markdown prose blocks.
            var runs = window.GetVisualDescendants().OfType<SelectableTextBlock>()
                .Where(t => t.Inlines is { Count: > 0 })
                .SelectMany(t => t.Inlines!.OfType<Run>()).ToList();

            var heading = runs.Single(r => r.Text == "Result");
            Assert.Equal(FontWeight.Bold, heading.FontWeight);

            var code = runs.Single(r => r.Text == "code");
            Assert.Contains("Menlo", code.FontFamily?.ToString());

            var bold = runs.Single(r => r.Text == "Done");
            Assert.Equal(FontWeight.Bold, bold.FontWeight);

            var items = window.GetVisualDescendants().OfType<SelectableTextBlock>()
                .Select(t => t.Inlines is { Count: > 0 } inlines
                    ? string.Concat(inlines.OfType<Run>().Select(run => run.Text)) : t.Text)
                .ToList();
            Assert.Contains("•  one", items);
            Assert.Contains("•  two", items);
        }
        finally
        {
            window?.Close();
            if (fresh != null)
            {
                using var close = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await fresh.ReleaseAsync(close.Token); } finally { fresh.Dispose(); }
            }
            session.Dispose();
        }
    }
}
