using System.Runtime.CompilerServices;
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

public sealed class MarkdownImageEmbedWindowTests
{
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task WorkspaceEmbedRendersMediumWithoutClickAndOpensPreview(bool fileUri) => WithWindow(
        folder => $"![alt]({(fileUri ? new Uri(Path.Combine(folder, "shot.png")).AbsoluteUri : "shot.png")})",
        async (window, model, _, token) =>
        {
            var image = await WaitForImage(window, token);
            Assert.Equal(new Size(480, 290), image.Bounds.Size);
            Assert.Empty(model.PreviewTabs);
            var history = window.GetVisualDescendants().OfType<TranscriptControl>().First();
            var offset = history.Offset;
            Click(window, Embed(window));
            await Until(window, () => model.PreviewImage != null, token);
            Assert.Single(model.PreviewTabs);
            Assert.Equal(offset, history.Offset);
        });

    [AvaloniaFact]
    public async Task OutsideFileNeedsOneClickThenLoadsInlineAndOpensPreview()
    {
        var outside = WorkspaceTestFolder.Create("cercano-embed-outside-").FullName;
        try
        {
            var path = Path.Combine(outside, "shot.png");
            var bytes = Png(2048, 1240);
            File.WriteAllBytes(path, bytes);
            await WithWindow(_ => $"![alt]({new Uri(path).AbsoluteUri})", async (window, model, _, token) =>
            {
                for (var i = 0; i < 20; i++) { Settle(window); await Task.Delay(10, token); }
                Assert.Equal("Load local image alt", AutomationProperties.GetName(Embed(window)));
                Assert.Null(Shown(window));
                Assert.Empty(model.PreviewTabs);

                Click(window, Embed(window));
                await Until(window, () => model.PreviewImage != null, token);
                Assert.Equal(new Size(480, 290), (await WaitForImage(window, token)).Bounds.Size);
                Assert.Equal(bytes, model.PreviewImage!.Data);
                Assert.Single(model.PreviewTabs);

                // Another chat shows none of it; returning uses the bytes of the still-open tab.
                File.Delete(path);
                model.Selected = Session.Other;
                await model.HistoryLoaded.WaitAsync(token);
                Settle(window);
                Assert.Empty(model.PreviewTabs);
                Assert.Equal("Load local image alt", AutomationProperties.GetName(Embed(window)));
                Assert.Null(Shown(window));
                model.Selected = Session.Chat;
                await model.HistoryLoaded.WaitAsync(token);
                await WaitForImage(window, token);

                // Closing the tab drops the bytes, so consent is needed again.
                model.ClosePreviewTab(Assert.Single(model.PreviewTabs));
                model.Selected = Session.Other;
                await model.HistoryLoaded.WaitAsync(token);
                Settle(window);
                model.Selected = Session.Chat;
                await model.HistoryLoaded.WaitAsync(token);
                Settle(window);
                Assert.Equal("Load local image alt", AutomationProperties.GetName(Embed(window)));
            });
        }
        finally { Directory.Delete(outside, true); }
    }

    [AvaloniaTheory]
    [InlineData("small.png", 120, 80)]
    [InlineData("tall.png", 75, 300)]
    public Task EmbedKeepsAspectAndNeverUpscales(string name, double width, double height) => WithWindow(
        _ => $"![alt]({name})",
        async (window, _, _, token) =>
            Assert.Equal(new Size(width, height), (await WaitForImage(window, token)).Bounds.Size));

    [AvaloniaFact]
    public Task EmbedShrinksWithTranscriptWidth() => WithWindow(_ => "![alt](shot.png)", async (window, _, _, token) =>
    {
        await WaitForImage(window, token);
        var history = window.GetVisualDescendants().OfType<TranscriptControl>().First();
        history.Width = 320;
        Settle(window);
        var size = Shown(window)!.Bounds.Size;
        Assert.InRange(size.Width, 100, 320);
        Assert.InRange(size.Width / size.Height, 1.6, 1.7);
        history.Width = double.NaN;
        Settle(window);
        Assert.Equal(new Size(480, 290), Shown(window)!.Bounds.Size);
    });

    [AvaloniaFact]
    public Task ImageLoadingAboveTheViewportKeepsTheReadingPlace() => WithWindow(
        _ => "![alt](late.png)\n\n" + string.Join("\n\n", Enumerable.Range(0, 80).Select(i => $"Paragraph {i}")),
        async (window, model, folder, token) =>
        {
            var history = window.GetVisualDescendants().OfType<TranscriptControl>().First();
            history.ScrollToRow(0, 600);
            Settle(window);
            var text = history.GetVisualDescendants().OfType<SelectableTextBlock>()
                .First(t => t.TranslatePoint(default, history)!.Value.Y > 100);
            var before = text.TranslatePoint(default, history)!.Value.Y;
            File.WriteAllBytes(Path.Combine(folder, "late.png"), Png(2048, 1240));
            model.Transcript.DevWorkDir = folder;
            // Re-attach so the embed retries in the folder that now holds the file.
            var embed = Embed(window);
            var strip = (Panel)embed.Parent!;
            strip.Children.Remove(embed);
            Dispatcher.UIThread.RunJobs();
            strip.Children.Add(embed);
            await WaitForImage(window, token);
            Assert.Equal(before, text.TranslatePoint(default, history)!.Value.Y, 1.0);
        });

    [Theory]
    [InlineData("https://example.com/a.png")]
    [InlineData("file://host/share/a.png")]
    [InlineData("file:///tmp/%2e%2e/a.png")]
    public void RemoteAndUnsafeEmbedsAreNotImages(string url) =>
        Assert.DoesNotContain(((MarkdownParagraph)MarkdownText.Parse($"![alt]({url})")[0]).Runs, r => r.Image);

    private static async Task WithWindow(Func<string, string> markdown,
        Func<MainWindow, WorkspaceViewModel, string, CancellationToken, Task> test)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var folder = WorkspaceTestFolder.Create("cercano-embed-").FullName;
        File.WriteAllBytes(Path.Combine(folder, "shot.png"), Png(2048, 1240));
        File.WriteAllBytes(Path.Combine(folder, "small.png"), Png(120, 80));
        File.WriteAllBytes(Path.Combine(folder, "tall.png"), Png(400, 1600));
        using var session = new Session(markdown(folder), folder);
        var model = new WorkspaceViewModel();
        await model.LoadAsync(session, "fixture", timeout.Token);
        var window = new MainWindow { Width = 1440, Height = 900, DataContext = model };
        window.Show();
        try
        {
            model.Selected = Session.Chat;
            await model.HistoryLoaded.WaitAsync(timeout.Token);
            Settle(window);
            await test(window, model, folder, timeout.Token);
        }
        finally
        {
            window.Close();
            Directory.Delete(folder, true);
        }
    }

    private static Button Embed(Window window) => window.GetVisualDescendants().OfType<Button>()
        .Single(b => (AutomationProperties.GetName(b) ?? "").EndsWith(" alt"));

    private static Image? Shown(Window window) =>
        Embed(window).GetVisualDescendants().OfType<Image>().SingleOrDefault(i => i.Source != null);

    private static async Task<Image> WaitForImage(Window window, CancellationToken token)
    {
        await Until(window, () => Shown(window) != null, token);
        return Shown(window)!;
    }

    private static async Task Until(Window window, Func<bool> done, CancellationToken token)
    {
        Settle(window);
        while (!done()) { await Task.Delay(10, token); Settle(window); }
    }

    private static void Click(Window window, Control target)
    {
        var point = target.TranslatePoint(new Rect(target.Bounds.Size).Center, window)!.Value;
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
    }

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
    }

    private static byte[] Png(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.Orange);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return png.ToArray();
    }

    private sealed class Session(string content, string folder) : IAgentSession
    {
        internal static readonly ChatSummary Chat = new("embed", "Embed fixture", "", "");
        internal static readonly ChatSummary Other = new("other", "Other fixture", "", "");
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([Chat, Other]);
        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield return new(false, [new() { Id = id + "-reply", Role = "assistant", Content = content }], folder);
        }
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
