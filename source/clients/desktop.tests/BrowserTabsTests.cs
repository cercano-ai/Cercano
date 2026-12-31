using Cercano.Desktop;
using Xunit;

namespace Cercano.Desktop.Tests;

public sealed class BrowserTabsTests
{
    private static readonly Uri Home = new("https://example.test/");
    private static readonly Uri Next = new("https://example.test/next");

    private sealed class FakeSurface(string chat, PreviewTab tab) : IBrowserSurface
    {
        public string Chat { get; } = chat;
        public PreviewTab Tab { get; } = tab;
        public bool? Visible { get; private set; }
        public int DisposeCount { get; private set; }
        public List<(Uri Destination, Action<BrowserState> Report)> Navigations { get; } = [];
        public Action<BrowserState> LastReport => Navigations[^1].Report;

        public void SetVisible(bool visible) => Visible = visible;
        public void Navigate(Uri destination, Action<BrowserState> report) => Navigations.Add((destination, report));
        public void Dispose() => DisposeCount++;
    }

    private sealed class Factory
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

    private static PreviewTab Tab(string name = "Page 1") => new(name, "turn-1", -1, active: false, "https://example.test/");

    private static (BrowserTabs Tabs, Factory Factory) Make()
    {
        var factory = new Factory();
        return (new BrowserTabs(factory.Create), factory);
    }

    [Fact]
    public void NothingStartsUntilABrowserTabOpens()
    {
        var (tabs, factory) = Make();
        using var _ = tabs;
        var document = Tab("Document");

        tabs.Select("chat-a", document);
        tabs.Select("chat-a", null);
        tabs.Navigate("chat-a", document, Home);
        tabs.Retry("chat-a", document);
        tabs.Close("chat-a", document);

        Assert.Empty(factory.Created);
        Assert.Null(tabs.State("chat-a", document));
    }

    [Fact]
    public void OpenStartsAVisibleSurfaceAndNavigates()
    {
        var (tabs, factory) = Make();
        using var _ = tabs;
        var tab = Tab();

        tabs.Open("chat-a", tab, Home);

        var surface = Assert.Single(factory.Created);
        Assert.Equal("chat-a", surface.Chat);
        Assert.Same(tab, surface.Tab);
        Assert.True(surface.Visible);
        Assert.Equal(Home, Assert.Single(surface.Navigations).Destination);
        Assert.Equal(BrowserState.Loading, tabs.State("chat-a", tab));

        surface.LastReport(BrowserState.Ready);
        Assert.Equal(BrowserState.Ready, tabs.State("chat-a", tab));
    }

    [Fact]
    public void SelectingANonBrowserTabHidesThePreviousSurfaceWithoutStartingOne()
    {
        var (tabs, factory) = Make();
        using var _ = tabs;
        var page = Tab();
        tabs.Open("chat-a", page, Home);

        tabs.Select("chat-a", Tab("Image 1"));

        var surface = Assert.Single(factory.Created);
        Assert.False(surface.Visible);

        tabs.Select("chat-a", page);
        Assert.True(surface.Visible);
        Assert.Single(factory.Created);

        tabs.Select("chat-a", null);
        Assert.False(surface.Visible);
    }

    [Fact]
    public void SameLookingTabsInDifferentChatsStaySeparate()
    {
        var (tabs, factory) = Make();
        using var _ = tabs;
        var first = Tab();
        var second = Tab();

        tabs.Open("chat-a", first, Home);
        tabs.Open("chat-b", second, Home);

        Assert.Equal(2, factory.Created.Count);
        var (a, b) = (factory.Created[0], factory.Created[1]);
        Assert.False(a.Visible);
        Assert.True(b.Visible);

        a.LastReport(BrowserState.Ready);
        Assert.Equal(BrowserState.Ready, tabs.State("chat-a", first));
        Assert.Equal(BrowserState.Loading, tabs.State("chat-b", second));
        Assert.Null(tabs.State("chat-b", first));
        Assert.Null(tabs.State("chat-a", second));

        tabs.Select("chat-a", first);
        Assert.True(a.Visible);
        Assert.False(b.Visible);

        tabs.Close("chat-a", first);
        Assert.Equal(1, a.DisposeCount);
        Assert.Equal(0, b.DisposeCount);
        Assert.Equal(BrowserState.Loading, tabs.State("chat-b", second));
    }

    [Fact]
    public void WrongChatIsANoOp()
    {
        var (tabs, factory) = Make();
        using var _ = tabs;
        var tab = Tab();
        tabs.Open("chat-a", tab, Home);
        var surface = Assert.Single(factory.Created);

        Assert.True(surface.Visible, "before selection");
        tabs.Select("chat-b", tab);
        Assert.True(surface.Visible, "after selection");
        tabs.Navigate("chat-b", tab, Next);
        tabs.Retry("chat-b", tab);
        tabs.Close("chat-b", tab);

        Assert.Single(factory.Created);
        Assert.Single(surface.Navigations);
        Assert.Equal(0, surface.DisposeCount);
        Assert.True(surface.Visible);
        Assert.Null(tabs.State("chat-b", tab));
        Assert.Equal(BrowserState.Loading, tabs.State("chat-a", tab));
    }

    [Fact]
    public void CallbacksFromAnEarlierNavigationAreIgnored()
    {
        var (tabs, factory) = Make();
        using var _ = tabs;
        var tab = Tab();
        tabs.Open("chat-a", tab, Home);
        var surface = Assert.Single(factory.Created);
        var stale = surface.LastReport;

        tabs.Navigate("chat-a", tab, Next);

        Assert.Equal(2, surface.Navigations.Count);
        Assert.Equal(Next, surface.Navigations[1].Destination);
        Assert.Equal(BrowserState.Loading, tabs.State("chat-a", tab));

        stale(BrowserState.Failed);
        Assert.Equal(BrowserState.Loading, tabs.State("chat-a", tab));
        stale(BrowserState.Crashed);
        Assert.Equal(BrowserState.Loading, tabs.State("chat-a", tab));
        Assert.Equal(0, surface.DisposeCount);

        surface.LastReport(BrowserState.Ready);
        Assert.Equal(BrowserState.Ready, tabs.State("chat-a", tab));
    }

    [Fact]
    public void CloseDuringLoadDisposesAndIgnoresLateResults()
    {
        var (tabs, factory) = Make();
        using var _ = tabs;
        var tab = Tab();
        tabs.Open("chat-a", tab, Home);
        var surface = Assert.Single(factory.Created);

        tabs.Close("chat-a", tab);

        Assert.Equal(1, surface.DisposeCount);
        Assert.Null(tabs.State("chat-a", tab));

        surface.LastReport(BrowserState.Ready);
        surface.LastReport(BrowserState.Crashed);
        Assert.Null(tabs.State("chat-a", tab));
        Assert.Equal(1, surface.DisposeCount);

        tabs.Close("chat-a", tab);
        Assert.Equal(1, surface.DisposeCount);
        tabs.Select("chat-a", tab);
        Assert.Single(factory.Created);
    }

    [Fact]
    public void CrashDisposesTheSurfaceAndKeepsTheCrashedState()
    {
        var (tabs, factory) = Make();
        using var _ = tabs;
        var tab = Tab();
        tabs.Open("chat-a", tab, Home);
        var surface = Assert.Single(factory.Created);
        var report = surface.LastReport;
        report(BrowserState.Ready);

        report(BrowserState.Crashed);

        Assert.Equal(1, surface.DisposeCount);
        Assert.Equal(BrowserState.Crashed, tabs.State("chat-a", tab));

        report(BrowserState.Ready);
        Assert.Equal(BrowserState.Crashed, tabs.State("chat-a", tab));

        tabs.Navigate("chat-a", tab, Next);
        tabs.Select("chat-a", tab);
        Assert.Single(factory.Created);
        Assert.Single(surface.Navigations);
        Assert.Equal(BrowserState.Crashed, tabs.State("chat-a", tab));
    }

    [Fact]
    public void RetryRecreatesTheSurfaceAndIgnoresOldCallbacks()
    {
        var (tabs, factory) = Make();
        using var _ = tabs;
        var tab = Tab();
        tabs.Open("chat-a", tab, Home);
        tabs.Navigate("chat-a", tab, Next);
        var old = factory.Created[0];
        var oldReport = old.LastReport;
        oldReport(BrowserState.Failed);
        Assert.Equal(BrowserState.Failed, tabs.State("chat-a", tab));

        tabs.Retry("chat-a", tab);

        Assert.Equal(2, factory.Created.Count);
        var fresh = factory.Created[1];
        Assert.Equal(1, old.DisposeCount);
        Assert.Equal("chat-a", fresh.Chat);
        Assert.Same(tab, fresh.Tab);
        Assert.True(fresh.Visible);
        Assert.Equal(Next, Assert.Single(fresh.Navigations).Destination);
        Assert.Equal(BrowserState.Loading, tabs.State("chat-a", tab));

        oldReport(BrowserState.Ready);
        oldReport(BrowserState.Crashed);
        Assert.Equal(BrowserState.Loading, tabs.State("chat-a", tab));
        Assert.Equal(0, fresh.DisposeCount);

        fresh.LastReport(BrowserState.Ready);
        Assert.Equal(BrowserState.Ready, tabs.State("chat-a", tab));
    }

    [Fact]
    public void RetryAfterCrashRecreatesTheSurface()
    {
        var (tabs, factory) = Make();
        using var _ = tabs;
        var tab = Tab();
        tabs.Open("chat-a", tab, Home);
        factory.Created[0].LastReport(BrowserState.Crashed);

        tabs.Retry("chat-a", tab);

        Assert.Equal(2, factory.Created.Count);
        Assert.Equal(Home, Assert.Single(factory.Created[1].Navigations).Destination);
        Assert.Equal(BrowserState.Loading, tabs.State("chat-a", tab));
    }

    [Fact]
    public void FailedFactoryReportsFailureAndRetryCanRecover()
    {
        var (tabs, factory) = Make();
        using var _ = tabs;
        var tab = Tab();
        factory.Fail = true;

        Assert.Null(Record.Exception(() => tabs.Open("chat-a", tab, Home)));

        Assert.Empty(factory.Created);
        Assert.Equal(BrowserState.Failed, tabs.State("chat-a", tab));
        Assert.Null(Record.Exception(() => tabs.Select("chat-a", tab)));
        Assert.Null(Record.Exception(() => tabs.Navigate("chat-a", tab, Next)));
        Assert.Null(Record.Exception(() => tabs.Retry("chat-a", tab)));
        Assert.Equal(BrowserState.Failed, tabs.State("chat-a", tab));

        factory.Fail = false;
        tabs.Retry("chat-a", tab);

        var surface = Assert.Single(factory.Created);
        Assert.True(surface.Visible);
        Assert.Single(surface.Navigations);
        Assert.Equal(BrowserState.Loading, tabs.State("chat-a", tab));
    }

    [Fact]
    public void ShutdownDisposesEverySurfaceOnceAndIgnoresLaterWork()
    {
        var (tabs, factory) = Make();
        var first = Tab();
        var second = Tab();
        tabs.Open("chat-a", first, Home);
        tabs.Open("chat-b", second, Home);
        var reports = factory.Created.Select(s => s.LastReport).ToList();

        tabs.Dispose();
        tabs.Dispose();

        Assert.All(factory.Created, s => Assert.Equal(1, s.DisposeCount));
        Assert.Null(tabs.State("chat-a", first));
        Assert.Null(tabs.State("chat-b", second));

        foreach (var report in reports) report(BrowserState.Ready);
        Assert.Null(tabs.State("chat-a", first));

        tabs.Open("chat-a", Tab(), Home);
        tabs.Retry("chat-a", first);
        tabs.Close("chat-b", second);
        Assert.Equal(2, factory.Created.Count);
        Assert.All(factory.Created, s => Assert.Equal(1, s.DisposeCount));
    }
}
