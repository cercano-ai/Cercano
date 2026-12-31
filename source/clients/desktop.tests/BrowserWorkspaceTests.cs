using Cercano.Desktop;
using Xunit;

namespace Cercano.Desktop.Tests;

// Offline workspace tests with a fake browser runtime; no engine, network or window.
public sealed class BrowserWorkspaceTests
{
    private sealed class FakeSurface(string chat, PreviewTab tab) : IBrowserSurface
    {
        public string Chat { get; } = chat;
        public PreviewTab Tab { get; } = tab;
        public bool? Visible { get; private set; }
        public int DisposeCount { get; private set; }
        public List<(Uri Destination, Action<BrowserState> Report, Action<Uri> Commit)> Navigations { get; } = [];

        public void SetVisible(bool visible) => Visible = visible;
        public void Navigate(Uri destination, Action<BrowserState> report) => throw new InvalidOperationException();
        public void Navigate(Uri destination, Action<BrowserState> report, Action<Uri> committed) =>
            Navigations.Add((destination, report, committed));
        public void Dispose() => DisposeCount++;
    }

    private sealed class Runtime
    {
        public List<FakeSurface> Created { get; } = [];
        public bool Fail { get; set; }

        public IBrowserSurface Create(string chat, PreviewTab tab)
        {
            if (Fail) throw new InvalidOperationException("Chromium unavailable");
            var surface = new FakeSurface(chat, tab);
            Created.Add(surface);
            return surface;
        }
    }

    private static ChatSummary Chat(string id) => new(id, id, "", "");

    private static (WorkspaceViewModel Vm, Runtime Runtime) Workspace()
    {
        var runtime = new Runtime();
        var vm = new WorkspaceViewModel { Selected = Chat("one") };
        vm.Browsers = new BrowserTabs(runtime.Create);
        return (vm, runtime);
    }

    // Leases come only from the policy, bound to the workspace's trusted current target.
    private static BrowserControlLease Bind(BrowserControlPolicy policy, BrowserTarget target) =>
        policy.Bind(target, target, isOwner: true, visible: true, default)
        ?? throw new InvalidOperationException("policy refused");

    private static BrowserTarget Current(WorkspaceViewModel vm, string task = "task") =>
        vm.BrowserControlTarget(task) ?? throw new InvalidOperationException("no target");

    private static void Load(FakeSurface surface, string url, int navigation = 0)
    {
        surface.Navigations[navigation].Commit(new Uri(url));
        surface.Navigations[navigation].Report(BrowserState.Ready);
    }

    [Fact]
    public void WithoutInjectionNothingOpensAndLinksAreUnchanged()
    {
        var vm = new WorkspaceViewModel { Selected = Chat("one") };
        Assert.Null(vm.Browsers);
        Assert.Null(vm.OpenSimulatedBrowserPreview("https://example.test/"));
        Assert.Empty(vm.PreviewTabs);
        Assert.False(vm.ShowingBrowserPreview);
        Assert.False(vm.CanRetryBrowser || vm.CanTakeBrowserControl || vm.CanCloseBrowser);
    }

    [Fact]
    public async Task MarkdownHttpsLinksStillUseTheExistingOpener()
    {
        var (vm, runtime) = Workspace();
        var row = new TranscriptRow("row", TranscriptKind.Assistant, "[x](https://example.test)");
        vm.Transcript.Append(row);
        var opened = new List<Uri>();
        vm.MarkdownLinkOpener = url => { opened.Add(url); return Task.CompletedTask; };
        await vm.OpenMarkdownLinkAsync(row, "https://example.test/page");
        Assert.Single(opened);
        Assert.Empty(runtime.Created);
        Assert.Empty(vm.PreviewTabs);
    }

    [Theory]
    [InlineData("http://example.test/")]
    [InlineData("https://user@example.test/")]
    [InlineData("file:///tmp/x.html")]
    [InlineData("javascript:alert(1)")]
    public void OnlyValidatedHttpsOpens(string target)
    {
        var (vm, runtime) = Workspace();
        Assert.Null(vm.OpenSimulatedBrowserPreview(target));
        Assert.Empty(runtime.Created);
        Assert.Empty(vm.PreviewTabs);
    }

    [Fact]
    public void HeaderShowsOnlyTheCommittedOrigin()
    {
        var (vm, runtime) = Workspace();
        var tab = vm.OpenSimulatedBrowserPreview("https://example.test/start?q=secret")!;
        Assert.True(tab.IsBrowser);
        Assert.False(tab.IsImage);
        Assert.True(vm.ShowingBrowserPreview);
        Assert.False(vm.ShowingImagePreview);
        var surface = Assert.Single(runtime.Created);
        Assert.True(surface.Visible);
        Assert.Equal("Loading…", vm.BrowserStatus);
        Assert.Equal("", vm.BrowserOrigin);
        Assert.False(vm.HasBrowserOrigin);
        Assert.Equal("Temporary session", WorkspaceViewModel.BrowserSessionText);

        surface.Navigations[0].Commit(new Uri("https://redirected.test:8443/landing?token=1"));
        surface.Navigations[0].Report(BrowserState.Ready);
        Assert.Equal("https://redirected.test:8443", vm.BrowserOrigin);
        Assert.Equal("Loaded", vm.BrowserStatus);
        Assert.Equal("You control this tab", vm.BrowserControlStatus);
        Assert.False(vm.CanRetryBrowser);
        Assert.False(vm.CanTakeBrowserControl);
        Assert.True(vm.CanCloseBrowser);
    }

    [Fact]
    public void SimulatedNavigationIgnoresStaleCommitsAndReports()
    {
        var (vm, runtime) = Workspace();
        vm.OpenSimulatedBrowserPreview("https://example.test/");
        var surface = Assert.Single(runtime.Created);
        Assert.True(vm.NavigateSimulatedBrowser("https://example.test/next"));
        Assert.False(vm.NavigateSimulatedBrowser("http://example.test/plain"));
        Assert.Equal(2, surface.Navigations.Count);

        surface.Navigations[0].Commit(new Uri("https://stale.test/"));
        surface.Navigations[0].Report(BrowserState.Failed);
        Assert.Equal("", vm.BrowserOrigin);
        Assert.Equal("Loading…", vm.BrowserStatus);
        Assert.Equal(0, surface.DisposeCount);

        surface.Navigations[1].Commit(new Uri("https://example.test/next"));
        Assert.Equal("https://example.test", vm.BrowserOrigin);
    }

    [Fact]
    public void SwitchingTabsAndChatsHidesAndRestoresTheSurface()
    {
        var (vm, runtime) = Workspace();
        var tab = vm.OpenSimulatedBrowserPreview("https://example.test/")!;
        var surface = Assert.Single(runtime.Created);
        var one = vm.Selected!;

        vm.Selected = Chat("two");
        Assert.False(surface.Visible);
        Assert.False(vm.ShowingBrowserPreview);
        Assert.Empty(vm.PreviewTabs);
        Assert.Null(vm.OpenSimulatedBrowserPreview("not a url"));
        Assert.Single(runtime.Created);

        vm.Selected = one;
        vm.ActivatePreviewTab(tab);
        Assert.True(surface.Visible);
        Assert.True(vm.ShowingBrowserPreview);
        Assert.Single(runtime.Created);
        Assert.Equal(0, surface.DisposeCount);
    }

    [Fact]
    public void ChatsWithOnlyOtherPreviewsNeverStartABrowser()
    {
        var (vm, runtime) = Workspace();
        vm.Selected = Chat("two");
        vm.Selected = Chat("three");
        vm.ClosePreview();
        Assert.Empty(runtime.Created);
        Assert.Equal("", vm.BrowserStatus);
        Assert.Equal("", vm.BrowserControlStatus);
    }

    [Fact]
    public void FailureEnablesRetryAndRetryRecreates()
    {
        var (vm, runtime) = Workspace();
        vm.OpenSimulatedBrowserPreview("https://example.test/");
        var first = Assert.Single(runtime.Created);
        first.Navigations[0].Commit(new Uri("https://example.test/"));
        first.Navigations[0].Report(BrowserState.Crashed);
        Assert.Equal(1, first.DisposeCount);
        Assert.Equal("The browser stopped unexpectedly.", vm.BrowserStatus);
        Assert.Equal("", vm.BrowserOrigin);
        Assert.True(vm.CanRetryBrowser);
        Assert.False(vm.NavigateSimulatedBrowser("https://example.test/next"));

        vm.RetryBrowser();
        Assert.Equal(2, runtime.Created.Count);
        Assert.Equal("Loading…", vm.BrowserStatus);
        Assert.False(vm.CanRetryBrowser);
    }

    [Fact]
    public void UnavailableRuntimeFailsWithoutBreakingThePane()
    {
        var (vm, runtime) = Workspace();
        runtime.Fail = true;
        Assert.NotNull(vm.OpenSimulatedBrowserPreview("https://example.test/"));
        Assert.Equal("The page could not be shown.", vm.BrowserStatus);
        Assert.True(vm.CanRetryBrowser);
        vm.RetryBrowser();
        Assert.True(vm.CanRetryBrowser);
        vm.CloseBrowser();
        Assert.Empty(vm.PreviewTabs);
        Assert.False(vm.ShowingBrowserPreview);
    }

    [Fact]
    public void CloseDuringLoadDisposesAndIgnoresLateResults()
    {
        var (vm, runtime) = Workspace();
        vm.OpenSimulatedBrowserPreview("https://example.test/");
        var surface = Assert.Single(runtime.Created);
        vm.CloseBrowser();
        Assert.Equal(1, surface.DisposeCount);
        Assert.Empty(vm.PreviewTabs);
        surface.Navigations[0].Commit(new Uri("https://late.test/"));
        surface.Navigations[0].Report(BrowserState.Ready);
        Assert.False(vm.ShowingBrowserPreview);
        Assert.Equal("", vm.BrowserOrigin);
        Assert.Equal(1, surface.DisposeCount);
    }

    [Fact]
    public void TakeoverRevokesTheAgentLease()
    {
        var (vm, runtime) = Workspace();
        vm.OpenSimulatedBrowserPreview("https://example.test/");
        Load(runtime.Created[0], "https://example.test/");
        var policy = new BrowserControlPolicy();
        var lease = Bind(policy, Current(vm));
        Assert.True(vm.GrantBrowserControl(lease));
        Assert.False(vm.GrantBrowserControl(Bind(new BrowserControlPolicy(), Current(vm, "other"))));
        Assert.Equal("Agent is controlling this tab", vm.BrowserControlStatus);
        Assert.True(vm.CanTakeBrowserControl);

        vm.TakeBrowserControl();
        Assert.False(lease.Active);
        Assert.Equal("You control this tab", vm.BrowserControlStatus);
        Assert.False(vm.CanTakeBrowserControl);
        // Control can be handed back only with a fresh binding.
        var again = Bind(policy, Current(vm));
        Assert.True(vm.GrantBrowserControl(again));
        Assert.True(again.Active);
    }

    [Fact]
    public void RejectsControlForAnotherSite()
    {
        var (vm, runtime) = Workspace();
        vm.OpenSimulatedBrowserPreview("https://example.test/");
        Load(runtime.Created[0], "https://other.test/landing?q=1");
        var current = Current(vm);
        Assert.Equal(new Uri("https://other.test"), current.Site);
        var forged = current with { Site = new Uri("https://example.test") };
        var lease = new BrowserControlPolicy().Bind(forged, forged, true, true, default);
        Assert.NotNull(lease);
        Assert.False(vm.GrantBrowserControl(lease!));
        Assert.False(vm.GrantBrowserControl(
            Bind(new BrowserControlPolicy(), current with { Site = new Uri("https://other.test:444") })));
        Assert.False(vm.CanTakeBrowserControl);
        Assert.True(vm.GrantBrowserControl(Bind(new BrowserControlPolicy(), current)));
    }

    [Fact]
    public void NoTargetUntilTheVisibleTabCommitsAndIsReady()
    {
        var (vm, runtime) = Workspace();
        Assert.Null(vm.BrowserControlTarget("task"));
        vm.OpenSimulatedBrowserPreview("https://example.test/");
        var surface = runtime.Created[0];
        Assert.Null(vm.BrowserControlTarget("task"));
        surface.Navigations[0].Report(BrowserState.Ready);
        Assert.Null(vm.BrowserControlTarget("task")); // ready without a commit
        surface.Navigations[0].Commit(new Uri("https://example.test/"));
        Assert.Null(vm.BrowserControlTarget("task")); // a commit waits for its own Ready
        surface.Navigations[0].Report(BrowserState.Ready);
        var target = Current(vm);
        Assert.Equal("one", target.Owner.Conversation);
        Assert.Same(vm.PreviewTabs.Single(), target.Tab);
        Assert.Null(vm.BrowserControlTarget(" "));
    }

    [Fact]
    public void NonHttpsCommitHasNoTarget()
    {
        var (vm, runtime) = Workspace();
        vm.OpenSimulatedBrowserPreview("https://example.test/");
        Load(runtime.Created[0], "http://example.test/");
        Assert.Null(vm.BrowserControlTarget("task"));
    }

    [Fact]
    public void RejectsAnotherChatsTabAndSession()
    {
        var (vm, runtime) = Workspace();
        var one = vm.Selected!;
        vm.OpenSimulatedBrowserPreview("https://example.test/");
        Load(runtime.Created[0], "https://example.test/");
        var target = Current(vm);
        using var foreign = new TemporaryBrowserSession(target.Owner);
        Assert.False(vm.GrantBrowserControl(Bind(new BrowserControlPolicy(), target with { Session = foreign })));
        using var otherOwner = new TemporaryBrowserSession(target.Owner with { Conversation = "two" });
        Assert.False(vm.GrantBrowserControl(Bind(new BrowserControlPolicy(),
            target with { Owner = otherOwner.Owner, Session = otherOwner })));

        vm.Selected = Chat("two");
        vm.OpenSimulatedBrowserPreview("https://example.test/");
        Load(runtime.Created[1], "https://example.test/");
        Assert.False(vm.GrantBrowserControl(Bind(new BrowserControlPolicy(), target)));
        vm.Selected = one;
        vm.ActivatePreviewTab(target.Tab);
        Assert.True(vm.GrantBrowserControl(Bind(new BrowserControlPolicy(), target)));
    }

    [Fact]
    public void NavigationAndRedirectsRevokeAndStaleBindingsFail()
    {
        var (vm, runtime) = Workspace();
        vm.OpenSimulatedBrowserPreview("https://example.test/");
        var surface = runtime.Created[0];
        Load(surface, "https://example.test/");
        var first = Current(vm);
        var lease = Bind(new BrowserControlPolicy(), first);
        Assert.True(vm.GrantBrowserControl(lease));

        // A redirect commit within the same navigation is a new document.
        surface.Navigations[0].Commit(new Uri("https://example.test/redirected"));
        Assert.False(lease.Active);
        Assert.False(vm.CanTakeBrowserControl);
        surface.Navigations[0].Report(BrowserState.Ready);
        var redirected = Current(vm);
        Assert.NotEqual(first.Navigation, redirected.Navigation);
        Assert.False(vm.GrantBrowserControl(Bind(new BrowserControlPolicy(), first)));

        var second = Bind(new BrowserControlPolicy(), redirected);
        Assert.True(vm.GrantBrowserControl(second));
        Assert.True(vm.NavigateSimulatedBrowser("https://example.test/next"));
        Assert.False(second.Active);
        Assert.Null(vm.BrowserControlTarget("task"));
        Assert.False(vm.GrantBrowserControl(Bind(new BrowserControlPolicy(), redirected)));
        Load(surface, "https://example.test/next", 1);
        Assert.True(vm.GrantBrowserControl(Bind(new BrowserControlPolicy(), Current(vm))));
    }

    [Fact]
    public void HidingOrSwitchingRevokesControl()
    {
        var (vm, runtime) = Workspace();
        var one = vm.Selected!;
        var tab = vm.OpenSimulatedBrowserPreview("https://example.test/")!;
        Load(runtime.Created[0], "https://example.test/");
        var lease = Bind(new BrowserControlPolicy(), Current(vm));
        Assert.True(vm.GrantBrowserControl(lease));
        vm.Selected = Chat("two");
        Assert.False(lease.Active);

        vm.Selected = one;
        vm.ActivatePreviewTab(tab);
        var target = Current(vm);
        var again = Bind(new BrowserControlPolicy(), target);
        Assert.True(vm.GrantBrowserControl(again));
        vm.OpenSimulatedBrowserPreview("https://example.test/other");
        Assert.False(again.Active);
        Assert.False(vm.GrantBrowserControl(Bind(new BrowserControlPolicy(), target)));

        vm.ActivatePreviewTab(tab);
        var third = Bind(new BrowserControlPolicy(), Current(vm));
        Assert.True(vm.GrantBrowserControl(third));
        vm.ClosePreview();
        Assert.False(third.Active);
    }

    [Fact]
    public void CrashCloseAndShutdownRevokeControlAndRelease()
    {
        var (vm, runtime) = Workspace();
        var crashed = vm.OpenSimulatedBrowserPreview("https://example.test/a")!;
        Load(runtime.Created[0], "https://example.test/a");
        var crashTarget = Current(vm);
        var crashLease = Bind(new BrowserControlPolicy(), crashTarget);
        Assert.True(vm.GrantBrowserControl(crashLease));
        runtime.Created[0].Navigations[0].Report(BrowserState.Crashed);
        Assert.False(crashLease.Active);
        Assert.True(crashTarget.Session.Lifetime.IsCancellationRequested);
        vm.RetryBrowser();
        Load(runtime.Created[1], "https://example.test/a");
        Assert.NotSame(crashTarget.Session, Current(vm).Session);
        Assert.Null(new BrowserControlPolicy().Bind(crashTarget, crashTarget, true, true, default));
        vm.ClosePreviewTab(crashed);

        var closed = vm.OpenSimulatedBrowserPreview("https://example.test/b")!;
        Load(runtime.Created[2], "https://example.test/b");
        var closeLease = Bind(new BrowserControlPolicy(), Current(vm));
        Assert.True(vm.GrantBrowserControl(closeLease));
        vm.ClosePreviewTab(closed);
        Assert.False(closeLease.Active);
        Assert.Equal(1, runtime.Created[2].DisposeCount);

        vm.OpenSimulatedBrowserPreview("https://example.test/c");
        Load(runtime.Created[3], "https://example.test/c");
        var openTarget = Current(vm);
        var openLease = Bind(new BrowserControlPolicy(), openTarget);
        Assert.True(vm.GrantBrowserControl(openLease));
        vm.ShutdownBrowsers();
        Assert.False(openLease.Active);
        Assert.True(openTarget.Session.Lifetime.IsCancellationRequested);
        Assert.Equal(1, runtime.Created[3].DisposeCount);
        Assert.Null(vm.Browsers);
        Assert.Null(vm.BrowserControlTarget("task"));
        Assert.False(vm.CanTakeBrowserControl);
        Assert.Null(vm.OpenSimulatedBrowserPreview("https://example.test/d"));
        Assert.Equal(4, runtime.Created.Count);
    }
}
