using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SkiaSharp;
using Cercano.Desktop.TestFixtures;
using Xunit;

namespace Cercano.Desktop.WindowTests;

/// An image the assistant created and presented in its live reply opens in the
/// right preview pane by itself, without moving focus, selection or scroll.
public sealed class ReplyImageAutoOpenWindowTests
{
    private const string Reference = "docs/features/desktop/transcript/sidebar-options.png";

    [AvaloniaFact]
    public async Task CreatedReplyImageOpensInPreviewPaneWithoutTouchingFocusSelectionOrScroll()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var folder = WorkspaceTestFolder.Create("cercano-autoopen-window-").FullName;
        var png = Png(48, 24, SKColors.Purple);
        var gate = new TaskCompletionSource();
        using var agent = new Scripted(() => Write(folder, Reference, png), gate.Task,
            Delta("Here are the options:\n\n![Three sidebar "), Delta($"designs]({Reference})"));
        var model = new WorkspaceViewModel();
        await model.LoadAsync(agent, "fixture", timeout.Token);
        var window = new MainWindow { DataContext = model, Width = 1440, Height = 900 };
        window.Show();
        try
        {
            Settle(window);
            model.Transcript.DevWorkDir = folder;
            model.Draft = "Draw three sidebar designs";
            var send = model.Send();
            // Streaming: the reply is drawn (and redrawn) but nothing opens yet.
            await WaitAsync(() => Enumerable.Range(0, model.Transcript.Count).Select(i => model.Transcript[i]).Any(r => r.Kind == TranscriptKind.Assistant && r.Text.Contains(".png)")), timeout.Token);
            Settle(window);
            Assert.Null(model.PreviewImage);
            Assert.Empty(model.PreviewTabs);

            // The user is typing in the composer and has selected their prompt text.
            var composer = EditorBox(window);
            composer.Focus();
            composer.Text = "next question";
            composer.CaretIndex = 4;
            var transcript = Assert.Single(window.GetVisualDescendants().OfType<TranscriptControl>(), t => t.IsEffectivelyVisible);
            // The chat title can show the same text; select the prompt in the transcript.
            var prompt = Assert.Single(transcript.GetVisualDescendants().OfType<SelectableTextBlock>(),
                t => (t.Text ?? "").StartsWith("Draw three", StringComparison.Ordinal) ||
                     t.Inlines?.OfType<Avalonia.Controls.Documents.Run>().FirstOrDefault()?.Text?.StartsWith("Draw three") == true);
            prompt.SelectionStart = 0;
            prompt.SelectionEnd = 4;
            var following = transcript.Following;
            var anchor = transcript.Anchor;

            gate.SetResult(); // the reply completes
            await send.WaitAsync(timeout.Token);
            await WaitAsync(() => model.PreviewImage != null, timeout.Token);
            Settle(window);

            var preview = Assert.IsType<ImageSurface>(window.FindControl<ImageSurface>("PreviewSurface"));
            Assert.True(window.FindControl<Grid>("PreviewPane")!.IsEffectivelyVisible);
            Assert.Equal(png, model.PreviewImage!.Data);
            Assert.Same(model.PreviewImage, preview.Block);
            var tab = Assert.Single(model.PreviewTabs);
            Assert.Equal(Reference, tab.Reference);
            Assert.True(composer.IsFocused);
            Assert.Equal("next question", composer.Text);
            Assert.Equal(4, composer.CaretIndex);
            Assert.Equal("Draw", prompt.SelectedText);
            Assert.Equal(following, transcript.Following);
            Assert.Equal(anchor, transcript.Anchor);

            // The inline thumbnail is still the click path into the same tab.
            Assert.Single(window.GetVisualDescendants().OfType<Button>(),
                b => Avalonia.Automation.AutomationProperties.GetName(b) == "Preview reply image Three sidebar designs");

            // A closed tab stays closed through later redraws.
            model.ClosePreviewTab(tab);
            window.Width = 1200;
            Settle(window);
            window.Width = 1440;
            Settle(window);
            await Task.Delay(50, timeout.Token);
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(model.PreviewTabs);
            Assert.Null(model.PreviewImage);
        }
        finally
        {
            window.Close();
            Directory.Delete(folder, true);
        }
    }

    [AvaloniaFact]
    public async Task UserHiddenPreviewPaneStaysHiddenButTabIsReady()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var folder = WorkspaceTestFolder.Create("cercano-autoopen-hidden-").FullName;
        var png = Png(20, 20, SKColors.Teal);
        using var agent = new Scripted(() => Write(folder, "out.png", png), Task.CompletedTask, Delta("![out](out.png)"));
        var model = new WorkspaceViewModel();
        await model.LoadAsync(agent, "fixture", timeout.Token);
        var window = new MainWindow { DataContext = model, Width = 1440, Height = 900 };
        window.Show();
        try
        {
            Settle(window);
            var toggle = window.FindControl<Avalonia.Controls.Primitives.ToggleButton>("PreviewToggle")!;
            toggle.IsChecked = !toggle.IsChecked;
            toggle.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Settle(window);
            Assert.False(window.FindControl<Grid>("PreviewPane")!.IsEffectivelyVisible);
            model.Transcript.DevWorkDir = folder;
            model.Draft = "draw";
            await model.Send().WaitAsync(timeout.Token);
            await WaitAsync(() => model.PreviewImage != null, timeout.Token);
            Settle(window);
            Assert.Single(model.PreviewTabs);
            Assert.False(window.FindControl<Grid>("PreviewPane")!.IsEffectivelyVisible);
        }
        finally
        {
            window.Close();
            Directory.Delete(folder, true);
        }
    }

    private static void Write(string folder, string reference, byte[] data)
    {
        var path = Path.Combine(folder, reference);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, data);
    }

    private static TextBox EditorBox(MainWindow window) =>
        Assert.IsAssignableFrom<TextBox>(window.FindControl<ChatEditor>("Composer")!.Child);

    private static async Task WaitAsync(Func<bool> done, CancellationToken token)
    {
        while (!done())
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

    private static byte[] Png(int width, int height, SKColor color)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(color);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return png.ToArray();
    }

    private static Agent.StreamProcessResponse Delta(string text) => new() { TokenDelta = new() { Content = text } };

    private sealed class Scripted(Action create, Task gate, params Agent.StreamProcessResponse[] deltas) : IAgentSession, ITurnSession
    {
        public string? PinnedConversation => null;

        public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Delay(20, token);
            create();
            foreach (var delta in deltas)
            {
                yield return delta;
                await Task.Delay(5, token);
            }
            await gate.WaitAsync(token);
            yield return new() { FinalResponse = new() };
        }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([]);
        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield break;
        }
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
