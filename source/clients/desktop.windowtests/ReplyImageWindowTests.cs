using System.Runtime.CompilerServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SkiaSharp;
using Cercano.Desktop.TestFixtures;
using Xunit;

namespace Cercano.Desktop.WindowTests;

/// Clicking an image in an assistant reply opens it in the right preview pane,
/// switches in place, and leaves the transcript scroll and text selection alone.
public sealed class ReplyImageWindowTests
{
    private const string Reference = "docs/features/desktop/transcript/B.png";

    [AvaloniaFact]
    public async Task ReplyImageClicksSwitchPreviewInPlaceAndKeepScrollAndSelection()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var folder = WorkspaceTestFolder.Create("cercano-reply-window-").FullName;
        var first = Png(64, 32, SKColors.Orange);
        var second = Png(40, 40, SKColors.Blue);
        var saved = Png(30, 20, SKColors.Green);
        Directory.CreateDirectory(Path.Combine(folder, "docs/features/desktop/transcript"));
        File.WriteAllBytes(Path.Combine(folder, Reference), first);
        File.WriteAllBytes(Path.Combine(folder, "other.png"), second);
        using var agent = new Session(saved);
        var model = new WorkspaceViewModel();
        await model.LoadAsync(agent, "fixture", timeout.Token);
        model.ToggleProject(""); // Open the folded No project group to click its chat.
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            window.UpdateLayout();
            Click(window, Assert.Single(window.GetVisualDescendants().OfType<Button>(),
                b => b.Content is TextBlock text && text.Text == "Reply chat"));
            await model.HistoryLoaded.WaitAsync(timeout.Token);
            model.Transcript.DevWorkDir = folder;
            // A live streamed reply referencing a second image.
            model.Transcript.Append(new TranscriptRow("live", TranscriptKind.Assistant,
                "Live: ![other](other.png)", streaming: true));
            Settle(window);

            var transcript = Assert.Single(window.GetVisualDescendants().OfType<TranscriptControl>(),
                t => t.IsEffectivelyVisible);
            var preview = Assert.IsType<ImageSurface>(window.FindControl<ImageSurface>("PreviewSurface"));
            Assert.True(window.FindControl<Grid>("PreviewPane")!.IsEffectivelyVisible);

            // Scroll away from the tail so the anchor is a real position, and select text.
            transcript.ScrollToRow(transcript.Shown.IndexFor(model.Transcript.Find("reply")!), 4);
            Settle(window);
            var anchor = transcript.Anchor;
            Assert.NotNull(anchor);

            // The Markdown image is a clickable reply-image button, not literal source.
            var texts = window.GetVisualDescendants().OfType<SelectableTextBlock>().ToList();
            Assert.DoesNotContain(texts, t => Rendered(t).Contains("![Compact activity]"));
            var compact = ReplyButton(window, "Preview reply image Compact activity");
            var other = ReplyButton(window, "Preview reply image other");
            var selectable = Assert.Single(window.GetVisualDescendants().OfType<SelectableTextBlock>(),
                t => Rendered(t).StartsWith("See the compact", StringComparison.Ordinal));
            selectable.SelectionStart = 0;
            selectable.SelectionEnd = 7;

            Click(window, compact);
            await WaitAsync(() => model.PreviewImage != null, timeout.Token);
            Assert.Equal(first, model.PreviewImage!.Data);
            Assert.Same(model.PreviewImage, preview.Block);
            Assert.Single(model.PreviewTabs);

            other = ReplyButton(window, "Preview reply image other");
            Click(window, other);
            await WaitAsync(() => model.PreviewImage?.Data?.SequenceEqual(second) == true, timeout.Token);
            Assert.Same(model.PreviewImage, preview.Block);
            Assert.Equal(2, model.PreviewTabs.Count);

            // Saved assistant image block thumbnail uses the same pane.
            Click(window, ReplyButton(window, "Preview reply image"));
            Assert.Equal(saved, model.PreviewImage!.Data);
            Assert.Equal(3, model.PreviewTabs.Count);

            // Re-clicking the first image reuses its tab.
            Click(window, ReplyButton(window, "Preview reply image Compact activity"));
            await WaitAsync(() => model.PreviewImage?.Data?.SequenceEqual(first) == true, timeout.Token);
            Assert.Equal(3, model.PreviewTabs.Count);

            Settle(window);
            Assert.Equal(anchor, transcript.Anchor);
            Assert.False(transcript.Following);
            Assert.Equal(0, selectable.SelectionStart);
            Assert.Equal(7, selectable.SelectionEnd);
            Assert.Equal("See the", selectable.SelectedText);
        }
        finally
        {
            window.Close();
            Directory.Delete(folder, true);
        }
    }

    private static Button ReplyButton(Window window, string name) =>
        Assert.Single(window.GetVisualDescendants().OfType<Button>(),
            b => AutomationProperties.GetName(b) == name && b.IsEffectivelyVisible);

    private static string Rendered(SelectableTextBlock text) =>
        text.Inlines is { Count: > 0 } inlines
            ? string.Concat(inlines.OfType<Avalonia.Controls.Documents.Run>().Select(r => r.Text))
            : text.Text ?? "";

    private static async Task WaitAsync(Func<bool> done, CancellationToken token, Func<bool>? alt = null)
    {
        while (!done() && !(alt?.Invoke() ?? false))
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10, token);
        }
    }

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    private static void Click(Window window, Control control)
    {
        window.UpdateLayout();
        Assert.True(control.Bounds.Width > 0 && control.Bounds.Height > 0, $"{control} must be arranged.");
        // Decoded thumbnails can extend past the transcript viewport; click the centre
        // of the part a user can actually see (inside every clipping ancestor) so the
        // transcript is not scrolled, and prove the real hit test lands on the control.
        var visible = new Rect(control.TranslatePoint(default, window)!.Value, control.Bounds.Size);
        foreach (var clip in control.GetVisualAncestors().OfType<Visual>().Where(v => v.ClipToBounds))
            visible = visible.Intersect(new Rect(clip.TranslatePoint(default, window)!.Value, clip.Bounds.Size));
        Assert.True(visible.Width > 0 && visible.Height > 0, $"{control} must be visible.");
        var point = visible.Center;
        Dispatcher.UIThread.RunJobs();
        // Hit testing reads the rendered scene. While an earlier batch is unrendered the render pass
        // skips committing, so the first tick renders that batch and the second renders this layout.
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Assert.True(window.InputHitTest(point) is Visual hit && hit.GetSelfAndVisualAncestors().Contains(control),
            $"{control} must receive the click at {point}.");
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        window.UpdateLayout();
    }

    private static byte[] Png(int width, int height, SKColor color)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(color);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return png.ToArray();
    }

    private sealed class Session(byte[] saved) : IAgentSession
    {
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("reply", "Reply chat", "", "")]);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            var turns = new List<Agent.PersistedTurn>();
            for (int i = 0; i < 30; i++)
                turns.Add(new() { Id = $"u{i}", Role = "user", Content = $"Question {i}\nline two\nline three" });
            turns.Add(new()
            {
                Id = "reply", Role = "assistant",
                Content = $"See the compact layout:\n\n![Compact activity]({Reference})",
                ContentJson = JsonSerializer.Serialize<object[]>([
                    new { type = "text", text = $"See the compact layout:\n\n![Compact activity]({Reference})" },
                    new { type = "image", media_type = "image/png", image_data = Convert.ToBase64String(saved) }
                ])
            });
            yield return new(false, turns);
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
