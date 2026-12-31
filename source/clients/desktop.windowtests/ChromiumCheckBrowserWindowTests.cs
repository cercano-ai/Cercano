#if CERCANO_CHROMIUM_BETA
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// `--browser-check` startup with an injected fake browser runtime. No engine, agent,
// network, credentials or saved user files.
public sealed class ChromiumCheckBrowserWindowTests
{
    private const string Sentence = $"Click {ChromiumCheckSession.LinkText} to open it in the browser pane.";

    private sealed class FakeSurface : IBrowserSurface
    {
        public Border Page { get; } = new() { Background = Brushes.White, MinHeight = 40 };
        public Control? View => Page;
        public List<Action<Uri>> Commits { get; } = [];
        public void SetVisible(bool visible) { }
        public void Navigate(Uri destination, Action<BrowserState> report) => throw new InvalidOperationException();
        public void Navigate(Uri destination, Action<BrowserState> report, Action<Uri> committed) => Commits.Add(committed);
        public void Dispose() { }
    }

    private static async Task WithCheck(bool beta, string[] args,
        Func<MainWindow, WorkspaceViewModel, List<FakeSurface>, List<Uri>, CancellationToken, Task> test)
    {
        Assert.Equal("1", Environment.GetEnvironmentVariable("CERCANO_DISABLE_CREDENTIALS"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var created = new List<FakeSurface>();
        var external = new List<Uri>();
        var model = new WorkspaceViewModel
        {
            MarkdownLinkOpener = url => { external.Add(url); return Task.CompletedTask; },
        };
        if (beta)
        {
            model.BrowserBeta = true;
            model.Browsers = new BrowserTabs((_, _) => { var s = new FakeSurface(); created.Add(s); return s; });
        }
        var window = new MainWindow { Width = 1100, Height = 740, DataContext = model };
        window.Show();
        try
        {
            await ChromiumCheckSession.StartAsync(model, args, timeout.Token);
            Settle(window);
            await test(window, model, created, external, timeout.Token);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public Task BrowserCheckLinkIsVisibleClickableAndOpensInjectedBrowserSurface() =>
        WithCheck(true, [ChromiumCheckSession.Flag], async (window, model, created, external, token) =>
        {
            Assert.Equal(ChromiumCheckSession.Chat.Id, model.Selected?.Id);
            Assert.False(model.CanSend);
            Assert.Contains(window.GetVisualDescendants().OfType<SelectableTextBlock>(),
                b => b.IsEffectivelyVisible && b.Inlines?.Text?.Contains("TEST ONLY") == true);
            var block = Assert.Single(window.GetVisualDescendants().OfType<SelectableTextBlock>(),
                b => b.Inlines?.Text == Sentence && b.IsEffectivelyVisible);
            var point = block.TranslatePoint(block.TextLayout.HitTestTextPosition("Click ".Length + 3).Center, window)!.Value;
            Assert.Same(block, window.InputHitTest(point));
            window.MouseMove(point);
            Assert.Equal(ChromiumCheckSession.LinkUrl, ToolTip.GetTip(block));
            Assert.Equal("Hand", block.Cursor?.ToString());
            Assert.Empty(created);
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            while (created.Count == 0)
            {
                await Task.Delay(10, token);
                Settle(window);
            }
            var surface = Assert.Single(created);
            Settle(window);
            Assert.True(model.ShowingBrowserPreview);
            Assert.Same(surface.Page, window.FindControl<Border>("BrowserSurfaceArea")!.Child);
            Assert.Empty(external);
            surface.Commits[^1](new Uri(ChromiumCheckSession.LinkUrl));
            Settle(window);
            Assert.Equal("https://example.com", model.BrowserOrigin.TrimEnd('/'));
        });

    [AvaloniaFact]
    public Task BrowserCheckFailsClosedWithoutPreparedBeta() =>
        WithCheck(false, [ChromiumCheckSession.Flag], (window, model, created, external, _) =>
        {
            Assert.Null(model.Selected);
            Assert.Equal(ChromiumCheckSession.Unavailable, model.Status);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<SelectableTextBlock>(),
                b => b.Inlines?.Text == Sentence);
            Assert.Empty(created);
            return Task.CompletedTask;
        });

    [AvaloniaFact]
    public Task BrowserCheckFailsClosedWithOtherArguments() =>
        WithCheck(true, [ChromiumCheckSession.Flag, "--dev-host"], (_, model, created, _, _) =>
        {
            Assert.Null(model.Selected);
            Assert.Equal(ChromiumCheckSession.Unavailable, model.Status);
            Assert.Empty(created);
            return Task.CompletedTask;
        });

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
    }
}
#endif
