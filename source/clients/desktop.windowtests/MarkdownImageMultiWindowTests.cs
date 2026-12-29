using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SkiaSharp;
using Cercano.Desktop.TestFixtures;
using Xunit;

namespace Cercano.Desktop.WindowTests;

/// A tall reply with three standalone images A, B and C, shown live and after resume.
/// Scrolling A into view must put A itself under the pointer; it is already inline
/// before any click, and the first click previews A's own bytes.
public sealed class MarkdownImageMultiWindowTests
{
    private static readonly (string Alt, string File, SKColor Color)[] Images =
    [
        ("Alpha chart", "a.png", SKColors.Red),
        ("Bravo chart", "b.png", SKColors.Green),
        ("Charlie chart", "c.png", SKColors.Blue),
    ];

    private static string Reply()
    {
        string Filler(string tag) => string.Join("\n\n", Enumerable.Range(0, 12).Select(i => $"{tag} paragraph {i} of prose."));
        return "Intro before the images.\n\n" + string.Join("\n\n", Images.Select(i =>
            $"![{i.Alt}]({i.File})\n\n{Filler(i.Alt[..1])}")) + "\n\nSee ![Bravo chart](b.png) inline in prose.";
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScrolledFirstImageIsTheHitTargetShownInlineAndPreviewsItsOwnBytes(bool resumed)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var folder = WorkspaceTestFolder.Create("cercano-multi-image-").FullName;
        var bytes = Images.ToDictionary(i => i.Alt, i => Png(600, 360, i.Color));
        foreach (var image in Images)
        {
            var path = Path.Combine(folder, image.File);
            File.WriteAllBytes(path, bytes[image.Alt]);
            // Not created by the turn, so nothing opens on its own.
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-1));
        }
        using var session = new Session(Reply(), folder, resumed);
        var model = new WorkspaceViewModel();
        await model.LoadAsync(session, "fixture", token);
        var window = new MainWindow { Width = 1440, Height = 900, DataContext = model };
        window.Show();
        try
        {
            if (resumed)
            {
                model.Selected = Session.Chat;
                await model.HistoryLoaded.WaitAsync(token);
            }
            else
            {
                Settle(window);
                model.Transcript.DevWorkDir = folder;
                model.Draft = "Draw three charts";
                await model.Send().WaitAsync(token);
            }
            Settle(window);
            var history = Assert.Single(window.GetVisualDescendants().OfType<TranscriptControl>(), t => t.IsEffectivelyVisible);
            Assert.True(history.Extent.Height > history.Viewport.Height * 1.5, "the reply must be taller than the viewport");

            // Scroll A into the middle of the viewport.
            var a = await Embed(window, "Alpha chart", token);
            var row = a.FindAncestorOfType<TranscriptTemplate>()!;
            var rowIndex = Enumerable.Range(0, history.Shown.Count).First(i => history.Shown[i].Id == RowId(model, row));
            var into = a.TranslatePoint(default, row)!.Value.Y;
            history.ScrollToRow(rowIndex, Math.Max(0, into - 150));
            await Until(window, () => Shown(a) != null, token);

            // Inline before any click, with nothing previewed yet.
            Assert.Empty(model.PreviewTabs);
            Assert.Null(model.PreviewImage);
            var shown = Shown(a)!;
            Assert.True(shown.Bounds.Width > 100 && shown.Bounds.Height > 50);

            // The point the pointer will press is visible and hits A, not B, C or prose.
            var center = shown.TranslatePoint(new Rect(shown.Bounds.Size).Center, window)!.Value;
            var viewport = new Rect(history.TranslatePoint(default, window)!.Value, history.Bounds.Size);
            Assert.True(viewport.Contains(center), $"A center {center} is outside the transcript viewport {viewport}");
            var hit = window.InputHitTest(center) as Visual;
            Assert.NotNull(hit);
            Assert.Same(a, hit as ReplyThumbnail ?? hit!.FindAncestorOfType<ReplyThumbnail>());

            // First click previews A's bytes.
            window.MouseMove(center);
            window.MouseDown(center, MouseButton.Left);
            window.MouseUp(center, MouseButton.Left);
            await Until(window, () => model.PreviewImage != null, token);
            Assert.Equal(bytes["Alpha chart"], model.PreviewImage!.Data);
            Assert.Equal("a.png", Assert.Single(model.PreviewTabs).Reference);
            Assert.Same(a, await Embed(window, "Alpha chart", token));
        }
        finally
        {
            window.Close();
            Directory.Delete(folder, true);
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StandaloneImageAltIsNotRepeatedAsFakeLinkButProseKeepsIt(bool resumed)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var folder = WorkspaceTestFolder.Create("cercano-multi-alt-").FullName;
        foreach (var image in Images) File.WriteAllBytes(Path.Combine(folder, image.File), Png(60, 40, image.Color));
        using var session = new Session(Reply(), folder, resumed);
        var model = new WorkspaceViewModel();
        await model.LoadAsync(session, "fixture", token);
        var window = new MainWindow { Width = 1440, Height = 900, DataContext = model };
        window.Show();
        try
        {
            if (resumed)
            {
                model.Selected = Session.Chat;
                await model.HistoryLoaded.WaitAsync(token);
            }
            else
            {
                Settle(window);
                model.Transcript.DevWorkDir = folder;
                model.Draft = "Draw three charts";
                await model.Send().WaitAsync(token);
            }
            Settle(window);
            var history = Assert.Single(window.GetVisualDescendants().OfType<TranscriptControl>(), t => t.IsEffectivelyVisible);
            history.ScrollToRow(0);
            Settle(window);
            var a = await Embed(window, "Alpha chart", token);
            await Until(window, () => Shown(a) != null, token);
            var row = a.FindAncestorOfType<TranscriptTemplate>()!;
            var texts = row.GetVisualDescendants().OfType<SelectableTextBlock>().ToList();
            string Text(SelectableTextBlock t) => t.Inlines is { Count: > 0 } inlines
                ? string.Concat(inlines.OfType<Run>().Select(r => r.Text)) : t.Text ?? "";

            // The standalone image shows its alt text once: as the caption, not also as a fake link.
            Assert.DoesNotContain(texts, t => Text(t).Trim() == "Alpha chart");
            Assert.Equal("Preview reply image Alpha chart", AutomationProperties.GetName(a));
            Assert.Contains(a.GetVisualDescendants().OfType<Image>(), i => AutomationProperties.GetName(i) == "Alpha chart");
            Assert.Single(a.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Alpha chart");

            // Surrounding prose stays selectable, including an image named mid-sentence.
            var intro = Assert.Single(texts, t => Text(t) == "Intro before the images.");
            intro.SelectAll();
            Assert.Equal("Intro before the images.", intro.SelectedText);
            Assert.Contains(texts, t => Text(t) == "See Bravo chart inline in prose.");
        }
        finally
        {
            window.Close();
            Directory.Delete(folder, true);
        }
    }

    private static string RowId(WorkspaceViewModel model, TranscriptTemplate view) =>
        Enumerable.Range(0, model.Transcript.Count).Select(i => model.Transcript[i])
            .Single(r => r.Kind == TranscriptKind.Assistant).Id;

    private static async Task<ReplyThumbnail> Embed(Window window, string alt, CancellationToken token)
    {
        ReplyThumbnail? found = null;
        await Until(window, () => (found = window.GetVisualDescendants().OfType<ReplyThumbnail>()
            .SingleOrDefault(b => b.Alt == alt)) != null, token);
        return found!;
    }

    private static Image? Shown(ReplyThumbnail embed) =>
        embed.GetVisualDescendants().OfType<Image>().SingleOrDefault(i => i.Source != null);

    private static async Task Until(Window window, Func<bool> done, CancellationToken token)
    {
        Settle(window);
        while (!done()) { await Task.Delay(10, token); Settle(window); }
    }

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
    }

    private static byte[] Png(int width, int height, SKColor color)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(color);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return png.ToArray();
    }

    private sealed class Session(string content, string folder, bool resumed) : IAgentSession, ITurnSession
    {
        internal static readonly ChatSummary Chat = new("multi", "Multi image fixture", "", "");
        public string? PinnedConversation => null;

        public async IAsyncEnumerable<Agent.StreamProcessResponse> SendAsync(string id, string text,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Delay(10, token);
            // Stream in pieces so the reply is rebuilt while it grows.
            for (var at = 0; at < content.Length; at += 97)
            {
                yield return new() { TokenDelta = new() { Content = content.Substring(at, Math.Min(97, content.Length - at)) } };
                await Task.Delay(2, token);
            }
            yield return new() { FinalResponse = new() };
        }

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>(resumed ? [Chat] : []);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            if (resumed) yield return new(false, [new() { Id = id + "-reply", Role = "assistant", Content = content }], folder);
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
