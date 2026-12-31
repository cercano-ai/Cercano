using Cercano.Desktop;
using Xunit;

namespace Cercano.Desktop.Tests;

// Offline beta tests: fake surfaces, synthetic URLs, injected opener. No engine, network or launch.
public sealed class BrowserBetaTests
{
    private sealed class FakeSurface : IBrowserSurface, IBrowserNavigation
    {
        public bool? Visible { get; private set; }
        public int DisposeCount { get; private set; }
        public bool ThrowOnCommand { get; set; }
        public List<int> Commands { get; } = [];
        public List<(Uri Destination, Action<BrowserState> Report, Action<Uri> Commit)> Navigations { get; } = [];

        public void SetVisible(bool visible) => Visible = visible;
        public void Navigate(Uri destination, Action<BrowserState> report) => throw new InvalidOperationException();
        public void Navigate(Uri destination, Action<BrowserState> report, Action<Uri> committed) =>
            Navigations.Add((destination, report, committed));
        public void Command(int action)
        {
            if (ThrowOnCommand) throw new InvalidOperationException("engine gone");
            Commands.Add(action);
        }
        public void Dispose() => DisposeCount++;
    }

    private sealed class PlainSurface : IBrowserSurface
    {
        public void SetVisible(bool visible) { }
        public void Navigate(Uri destination, Action<BrowserState> report) { }
        public void Dispose() { }
    }

    private static ChatSummary Chat(string id) => new(id, id, "", "");

    private static (WorkspaceViewModel Vm, List<FakeSurface> Created, TranscriptRow Row, List<Uri> Opened) Workspace(
        bool beta = true, bool inject = true)
    {
        var created = new List<FakeSurface>();
        var vm = new WorkspaceViewModel { Selected = Chat("one") };
        var row = new TranscriptRow("row", TranscriptKind.Assistant, "[x](https://example.test)");
        vm.Transcript.Append(row);
        var opened = new List<Uri>();
        vm.MarkdownLinkOpener = url => { opened.Add(url); return Task.CompletedTask; };
        if (inject)
            vm.Browsers = new BrowserTabs((_, _) =>
            {
                var surface = new FakeSurface();
                created.Add(surface);
                return surface;
            });
        vm.BrowserBeta = beta;
        return (vm, created, row, opened);
    }

    private static void Load(FakeSurface surface, string url, int navigation = 0)
    {
        surface.Navigations[navigation].Commit(new Uri(url));
        surface.Navigations[navigation].Report(BrowserState.Ready);
    }

    [Fact]
    public void BetaIsOffByDefault()
    {
        var vm = new WorkspaceViewModel();
        Assert.False(vm.BrowserBeta);
        Assert.False(vm.ShowBrowserBetaWarning);
        Assert.Equal("", vm.BrowserBetaWarning);
    }

    [Fact]
    public async Task WithoutBetaHttpsLinksUseTheSystemOpener()
    {
        var (vm, created, row, opened) = Workspace(beta: false);
        await vm.OpenMarkdownLinkAsync(row, "https://example.test/page");
        Assert.Equal("https://example.test/page", Assert.Single(opened).AbsoluteUri);
        Assert.Empty(created);
        Assert.Empty(vm.PreviewTabs);
    }

    [Fact]
    public async Task BetaWithoutInjectionKeepsOrdinaryBehavior()
    {
        var (vm, _, row, opened) = Workspace(inject: false);
        await vm.OpenMarkdownLinkAsync(row, "https://example.test/page");
        Assert.Single(opened);
        Assert.Empty(vm.PreviewTabs);
    }

    [Fact]
    public async Task BetaRoutesActivatedHttpsLinkToThePane()
    {
        var (vm, created, row, opened) = Workspace();
        await vm.OpenMarkdownLinkAsync(row, "https://example.test/page?q=1");
        Assert.Empty(opened);
        var surface = Assert.Single(created);
        Assert.Equal("https://example.test/page?q=1", surface.Navigations[0].Destination.AbsoluteUri);
        Assert.True(Assert.Single(vm.PreviewTabs).IsBrowser);
        Assert.True(vm.ShowingBrowserPreview);
    }

    [Theory]
    [InlineData("http://example.test/")]
    [InlineData("https://user@example.test/")]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,<p>generated</p>")]
    public async Task BetaNeverOpensNonHttpsOrGeneratedTargets(string target)
    {
        var (vm, created, row, opened) = Workspace();
        await vm.OpenMarkdownLinkAsync(row, target);
        Assert.Empty(created);
        Assert.Empty(opened);
        Assert.DoesNotContain(vm.PreviewTabs, tab => tab.IsBrowser);
    }

    [Fact]
    public async Task BetaIgnoresRowsNotInTheDisplayedTranscript()
    {
        var (vm, created, _, opened) = Workspace();
        var stray = new TranscriptRow("stray", TranscriptKind.Assistant, "[x](https://example.test)");
        await vm.OpenMarkdownLinkAsync(stray, "https://example.test/");
        Assert.Empty(created);
        Assert.Empty(opened);
    }

    [Fact]
    public async Task WarningPersistsWhileBrowsingAndOriginIsCommittedOnly()
    {
        var (vm, created, row, _) = Workspace();
        await vm.OpenMarkdownLinkAsync(row, "https://example.test/start?token=secret");
        Assert.True(vm.ShowBrowserBetaWarning);
        Assert.Equal("Local Chromium beta — security updates pending. Avoid sensitive sites.", vm.BrowserBetaWarning);
        Assert.Equal("", vm.BrowserOrigin);
        Load(created[0], "https://landing.test:8443/after?x=1");
        Assert.Equal("https://landing.test:8443", vm.BrowserOrigin);
        Assert.True(vm.ShowBrowserBetaWarning);
        created[0].Navigations[0].Report(BrowserState.Crashed);
        Assert.True(vm.ShowBrowserBetaWarning);
        vm.CloseBrowser();
        Assert.False(vm.ShowBrowserBetaWarning);
        Assert.Equal("", vm.BrowserBetaWarning);
    }

    [Fact]
    public async Task BackForwardReloadReachTheSurfaceAndClearOrigin()
    {
        var (vm, created, row, _) = Workspace();
        await vm.OpenMarkdownLinkAsync(row, "https://example.test/");
        var surface = created[0];
        Load(surface, "https://example.test/");
        Assert.True(vm.ShowBrowserNavigation);
        Assert.True(vm.CanGoBackBrowser && vm.CanGoForwardBrowser && vm.CanReloadBrowser);

        vm.BrowserBack();
        Assert.Equal("", vm.BrowserOrigin);
        Assert.Equal("Loading…", vm.BrowserStatus);
        vm.BrowserForward();
        vm.BrowserReload();
        Assert.Equal(new[] { 1, 2, 3 }, surface.Commands);
        Assert.False(vm.CommandBrowser(0));
        Assert.False(vm.CommandBrowser(4));
        Assert.Equal(3, surface.Commands.Count);

        // Engine results come back through the current navigation callbacks.
        Load(surface, "https://example.test/again");
        Assert.Equal("https://example.test", vm.BrowserOrigin);
    }

    [Fact]
    public async Task CommandsUnavailableAfterFailureOrWithoutNavigationSupport()
    {
        var (vm, created, row, _) = Workspace();
        await vm.OpenMarkdownLinkAsync(row, "https://example.test/");
        created[0].ThrowOnCommand = true;
        Assert.False(vm.CommandBrowser(BrowserCommandForTests.Reload));
        Assert.Equal("The page could not be shown.", vm.BrowserStatus);
        Assert.Equal(1, created[0].DisposeCount);
        Assert.False(vm.CanReloadBrowser);
        Assert.True(vm.CanRetryBrowser);
        vm.RetryBrowser();
        Assert.Equal(2, created.Count);
        Assert.True(vm.CanReloadBrowser);

        var plain = new WorkspaceViewModel { Selected = Chat("one"), Browsers = new BrowserTabs((_, _) => new PlainSurface()) };
        plain.BrowserBeta = true;
        plain.OpenSimulatedBrowserPreview("https://example.test/");
        Assert.False(plain.CanReloadBrowser);
        Assert.False(plain.CommandBrowser(BrowserCommandForTests.Reload));
    }

    [Fact]
    public async Task OpenExternallyUsesTheCommittedHttpsUrlOnly()
    {
        var (vm, created, row, opened) = Workspace();
        await vm.OpenMarkdownLinkAsync(row, "https://example.test/requested");
        Assert.False(vm.CanOpenBrowserExternally);
        await vm.OpenBrowserExternallyAsync();
        Assert.Empty(opened);

        Load(created[0], "https://redirected.test/landing");
        Assert.True(vm.CanOpenBrowserExternally);
        await vm.OpenBrowserExternallyAsync();
        Assert.Equal("https://redirected.test/landing", Assert.Single(opened).AbsoluteUri);

        created[0].Navigations[0].Commit(new Uri("http://plain.test/"));
        Assert.False(vm.CanOpenBrowserExternally);
        await vm.OpenBrowserExternallyAsync();
        Assert.Single(opened);
    }

    [Fact]
    public async Task OpenExternallyFailureIsReported()
    {
        var (vm, created, row, _) = Workspace();
        await vm.OpenMarkdownLinkAsync(row, "https://example.test/");
        Load(created[0], "https://example.test/");
        vm.MarkdownLinkOpener = _ => Task.FromException(new System.ComponentModel.Win32Exception());
        await vm.OpenBrowserExternallyAsync();
        Assert.Contains("Could not open", vm.Status);
    }

    [Fact]
    public async Task BetaHasNoAgentControls()
    {
        var (vm, created, row, _) = Workspace();
        await vm.OpenMarkdownLinkAsync(row, "https://example.test/");
        Load(created[0], "https://example.test/");
        Assert.False(vm.ShowBrowserAgentControls);
        Assert.Null(vm.BrowserControlTarget("task"));
        Assert.False(vm.CanTakeBrowserControl);

        // A lease minted while beta was off is revoked when beta turns on and cannot be granted.
        vm.BrowserBeta = false;
        var target = vm.BrowserControlTarget("task")!;
        var lease = new BrowserControlPolicy().Bind(target, target, true, true, default)!;
        Assert.True(vm.GrantBrowserControl(lease));
        vm.BrowserBeta = true;
        Assert.False(lease.Active);
        var again = new BrowserControlPolicy().Bind(target, target, true, true, default)!;
        Assert.False(vm.GrantBrowserControl(again));
    }

    [Fact]
    public async Task SwitchingChatsHidesWarningAndCommands()
    {
        var (vm, created, row, _) = Workspace();
        await vm.OpenMarkdownLinkAsync(row, "https://example.test/");
        vm.Selected = Chat("two");
        Assert.False(vm.ShowBrowserBetaWarning);
        Assert.False(vm.CanReloadBrowser);
        Assert.False(vm.CommandBrowser(BrowserCommandForTests.Back));
        Assert.Empty(created[0].Commands);
    }

    private static class BrowserCommandForTests
    {
        public const int Back = 1, Reload = 3;
    }
}
