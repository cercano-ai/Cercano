using System.Runtime.CompilerServices;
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

// Normal opted-in beta workspace (not `--browser-check`): a regular fixture chat with the beta
// enabled the way ChromiumBeta.Connect does, but with simulated surfaces. No engine, agent,
// network, credentials, system browser or saved user files.
public sealed class BrowserBetaWorkspaceWindowTests
{
    private const string Alpha = "Alpha page";
    private const string AlphaUrl = "https://alpha.example.test/start";
    private const string Beta = "Beta page";
    private const string BetaUrl = "https://beta.example.test/next";
    private static readonly string Sentence = $"See {Alpha} and {Beta} here.";

    private sealed class FakeSurface : IBrowserSurface, IBrowserNavigation
    {
        public Border Page { get; } = new() { Background = Brushes.White, MinHeight = 40 };
        public Control? View => Page;
        public bool? Visible { get; private set; }
        public int DisposeCount { get; private set; }
        public List<int> Commands { get; } = [];
        public List<(Uri Destination, Action<BrowserState> Report, Action<Uri> Commit)> Navigations { get; } = [];

        public void SetVisible(bool visible) => Visible = visible;
        public void Navigate(Uri destination, Action<BrowserState> report) => throw new InvalidOperationException();
        public void Navigate(Uri destination, Action<BrowserState> report, Action<Uri> committed) =>
            Navigations.Add((destination, report, committed));
        public void Command(int action) => Commands.Add(action);
        public void Dispose() => DisposeCount++;
    }

    [AvaloniaFact]
    public Task UserClickedLinksBrowseSwitchRestoreAndClose() => WithBetaWorkspace(async (window, model, created, external, token) =>
    {
        var area = window.FindControl<Border>("BrowserSurfaceArea")!;
        Assert.True(model.BrowserBeta);
        Assert.Equal(Session.Chat.Id, model.Selected?.Id);
        Assert.False(model.ShowingBrowserPreview);

        // User click on an HTTPS transcript link opens the pane, not the system browser.
        var block = Text(window, Sentence);
        var alphaPoint = Glyph(window, block, "See ".Length + 2);
        window.MouseMove(alphaPoint);
        Assert.Equal(AlphaUrl, ToolTip.GetTip(block));
        Assert.Equal("Hand", block.Cursor?.ToString());
        Assert.Empty(created);
        Click(window, alphaPoint);
        var a = await WaitForSurface(window, created, 1, token);
        Assert.Equal(AlphaUrl, Assert.Single(a.Navigations).Destination.AbsoluteUri);
        Assert.True(model.ShowingBrowserPreview);
        Assert.Same(a.Page, area.Child);
        Assert.Equal("", model.BrowserOrigin);
        Assert.False(window.FindControl<TextBlock>("BrowserOrigin")!.IsEffectivelyVisible);

        Load(a, "https://alpha.example.test/landing");
        Settle(window);
        Assert.Equal("https://alpha.example.test", window.FindControl<TextBlock>("BrowserOrigin")!.Text);
        Assert.Equal("Loaded", window.FindControl<TextBlock>("BrowserStatus")!.Text);

        // Back, forward and reload through the header buttons reach the visible surface.
        Click(window, Button(window, "BrowserBack"));
        Assert.Equal("", model.BrowserOrigin);
        Assert.Equal("Loading…", window.FindControl<TextBlock>("BrowserStatus")!.Text);
        Load(a, "https://alpha.example.test/previous");
        Settle(window);
        Click(window, Button(window, "BrowserForward"));
        Load(a, "https://alpha.example.test/landing");
        Settle(window);
        Click(window, Button(window, "BrowserReload"));
        Load(a, "https://alpha.example.test/landing");
        Settle(window);
        Assert.Equal(new[] { BrowserCommand.Back, BrowserCommand.Forward, BrowserCommand.Reload }, a.Commands);
        Assert.Equal("https://alpha.example.test", model.BrowserOrigin);
        Assert.Same(a.Page, area.Child);

        // A second clicked link opens a second tab and hides the first without disposing it.
        Click(window, Glyph(window, Text(window, Sentence), $"See {Alpha} and ".Length + 2));
        var b = await WaitForSurface(window, created, 2, token);
        Assert.Equal(BetaUrl, Assert.Single(b.Navigations).Destination.AbsoluteUri);
        Assert.Same(b.Page, area.Child);
        Assert.Null(a.Page.Parent);
        Assert.False(a.Visible);
        Assert.Equal(2, model.PreviewTabs.Count(t => t.IsBrowser));
        Assert.Equal("", model.BrowserOrigin);
        Load(b, BetaUrl);
        Settle(window);
        Assert.Equal("https://beta.example.test", model.BrowserOrigin);

        // Restoring the first tab via its tab button brings back the same surface and origin.
        Click(window, TabButton(window, "alpha.example.test"));
        Assert.Same(a.Page, area.Child);
        Assert.True(a.Visible);
        Assert.Null(b.Page.Parent);
        Assert.False(b.Visible);
        Assert.Equal("https://alpha.example.test", model.BrowserOrigin);
        Assert.Single(a.Navigations);
        Assert.All(created, s => Assert.Equal(0, s.DisposeCount));

        // Commands only reach the visible tab.
        Click(window, Button(window, "BrowserReload"));
        Assert.Equal(4, a.Commands.Count);
        Assert.Empty(b.Commands);
        Load(a, "https://alpha.example.test/landing");
        Settle(window);

        // Switching back to the second tab restores it too.
        Click(window, TabButton(window, "beta.example.test"));
        Assert.Same(b.Page, area.Child);
        Assert.Equal("https://beta.example.test", model.BrowserOrigin);

        // Close from the header disposes only the visible tab; the other stays.
        Click(window, Button(window, "BrowserClose"));
        Assert.Equal(1, b.DisposeCount);
        Assert.Null(b.Page.Parent);
        Assert.Equal(0, a.DisposeCount);
        var remaining = Assert.Single(model.PreviewTabs, t => t.IsBrowser);
        model.ActivatePreviewTab(remaining);
        Settle(window);
        Assert.Same(a.Page, area.Child);

        // Closing the last browser tab via its tab close button removes the surface.
        Click(window, Assert.Single(window.GetVisualDescendants().OfType<Button>(),
            x => Avalonia.Automation.AutomationProperties.GetName(x) == "Close browser tab" && x.IsEffectivelyVisible));
        Assert.Equal(1, a.DisposeCount);
        Assert.Null(area.Child);
        Assert.False(model.ShowingBrowserPreview);
        Assert.DoesNotContain(model.PreviewTabs, t => t.IsBrowser);
        Assert.Equal(2, created.Count);
        Assert.Empty(external);
    });

    // Regression: the retired beta banner stays gone and the header uses icon buttons that keep
    // a tooltip and an accessible name; Retry only appears after a failure.
    [AvaloniaFact]
    public Task ReadyHeaderHasNoBannerAndIconButtons() => WithBetaWorkspace(async (window, model, created, _, token) =>
    {
        Click(window, Glyph(window, Text(window, Sentence), "See ".Length + 2));
        var a = await WaitForSurface(window, created, 1, token);
        Load(a, AlphaUrl);
        Settle(window);
        Assert.Equal("Loaded", window.FindControl<TextBlock>("BrowserStatus")!.Text);

        Assert.Null(window.FindControl<Control>("BrowserBetaBanner"));
        Assert.Null(window.FindControl<Control>("BrowserBetaWarning"));
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible &&
            (Avalonia.Automation.AutomationProperties.GetName(t) == "Browser beta warning" ||
             t.Text?.Contains("security updates pending", StringComparison.Ordinal) == true));

        foreach (var name in new[] { "BrowserBack", "BrowserForward", "BrowserReload", "BrowserOpenExternal", "BrowserClose" })
        {
            var button = window.FindControl<Button>(name);
            Assert.True(button is { IsEffectivelyVisible: true }, $"{name} not visible");
            Assert.True(button!.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>()
                .Any(p => p.IsEffectivelyVisible && p.Data != null), $"{name} has no Path icon");
            Assert.False(string.IsNullOrWhiteSpace(ToolTip.GetTip(button) as string), $"{name} has no tooltip");
            Assert.False(string.IsNullOrWhiteSpace(Avalonia.Automation.AutomationProperties.GetName(button)),
                $"{name} has no accessible name");
        }

        Assert.False(window.FindControl<Button>("BrowserRetry")!.IsEffectivelyVisible);
    });

    private static async Task WithBetaWorkspace(
        Func<MainWindow, WorkspaceViewModel, List<FakeSurface>, List<Uri>, CancellationToken, Task> test)
    {
        Assert.Equal("1", Environment.GetEnvironmentVariable("CERCANO_DISABLE_CREDENTIALS"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var created = new List<FakeSurface>();
        var external = new List<Uri>();
        using var session = new Session();
        var model = new WorkspaceViewModel
        {
            MarkdownLinkOpener = url => { external.Add(url); return Task.CompletedTask; },
        };
        // Same opt-in as ChromiumBeta.Connect, with simulated surfaces.
        model.BrowserBeta = true;
        model.Browsers = new BrowserTabs((_, _) => { var s = new FakeSurface(); created.Add(s); return s; });
        await model.LoadAsync(session, "fixture", timeout.Token);
        var window = new MainWindow { Width = 1100, Height = 740, DataContext = model };
        window.Show();
        try
        {
            model.Selected = Session.Chat;
            await model.HistoryLoaded.WaitAsync(timeout.Token);
            Settle(window);
            await test(window, model, created, external, timeout.Token);
        }
        finally { window.Close(); }
    }

    private static async Task<FakeSurface> WaitForSurface(Window window, List<FakeSurface> created, int count,
        CancellationToken token)
    {
        while (created.Count < count)
        {
            await Task.Delay(10, token);
            Settle(window);
        }
        Settle(window);
        Assert.Equal(count, created.Count);
        return created[^1];
    }

    private static void Load(FakeSurface surface, string url)
    {
        surface.Navigations[^1].Commit(new Uri(url));
        surface.Navigations[^1].Report(BrowserState.Ready);
    }

    private static Button Button(Window window, string name)
    {
        var button = window.FindControl<Button>(name)!;
        Assert.True(button.IsEffectivelyVisible && button.IsEffectivelyEnabled, $"{name} not usable");
        return button;
    }

    private static Button TabButton(Window window, string name) =>
        Assert.Single(window.GetVisualDescendants().OfType<Button>(),
            b => b.Classes.Contains("tab-name") && Equals(b.Content, name) && b.IsEffectivelyVisible);

    private static void Click(Window window, Control control)
    {
        var point = control.TranslatePoint(new Rect(control.Bounds.Size).Center, window)!.Value;
        Assert.True(window.InputHitTest(point) is Visual hit &&
            (ReferenceEquals(hit, control) || hit.GetVisualAncestors().Contains(control)), $"{control.Name} not hit");
        Click(window, point);
    }

    private static void Click(Window window, Point point)
    {
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Settle(window);
    }

    private static SelectableTextBlock Text(Window window, string value) =>
        Assert.Single(window.GetVisualDescendants().OfType<SelectableTextBlock>(),
            b => b.Inlines?.Text == value && b.IsEffectivelyVisible);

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

    private sealed class Session : IAgentSession
    {
        internal static readonly ChatSummary Chat = new("beta-workspace", "Beta workspace fixture", "", "");

        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([Chat]);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            yield return new(false, [new() { Id = "reply", Role = "assistant",
                Content = $"See [{Alpha}]({AlphaUrl}) and [{Beta}]({BetaUrl}) here." }]);
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
