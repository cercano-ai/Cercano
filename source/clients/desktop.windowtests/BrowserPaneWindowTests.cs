using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Real MainWindow with a fake browser runtime. No engine, network, credentials or native app.
public sealed class BrowserPaneWindowTests
{
    private sealed class FakeSurface : IBrowserSurface
    {
        public Border Page { get; } = new() { Background = Brushes.White, MinHeight = 40 };
        public Control? View => Page;
        public bool? Visible { get; private set; }
        public int DisposeCount { get; private set; }
        public List<(Action<BrowserState> Report, Action<Uri> Commit)> Navigations { get; } = [];

        public void SetVisible(bool visible) => Visible = visible;
        public void Navigate(Uri destination, Action<BrowserState> report) => throw new InvalidOperationException();
        public void Navigate(Uri destination, Action<BrowserState> report, Action<Uri> committed) =>
            Navigations.Add((report, committed));
        public void Dispose() => DisposeCount++;
    }

    private sealed class Runtime
    {
        public List<FakeSurface> Created { get; } = [];

        public IBrowserSurface Create(string chat, PreviewTab tab)
        {
            var surface = new FakeSurface();
            Created.Add(surface);
            return surface;
        }
    }

    private static void Layout(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    private static void Load(FakeSurface surface, string url)
    {
        surface.Navigations[^1].Commit(new Uri(url));
        surface.Navigations[^1].Report(BrowserState.Ready);
    }

    private static (MainWindow Window, WorkspaceViewModel Vm, Runtime Runtime, Border Area, Border Header) Open()
    {
        var runtime = new Runtime();
        var vm = new WorkspaceViewModel { Selected = new("one", "one", "", "") };
        vm.Transcript.DevWorkDir = Path.GetFullPath("synthetic workspace");
        vm.Browsers = new BrowserTabs(runtime.Create);
        var window = new MainWindow { DataContext = vm };
        window.Show();
        return (window, vm, runtime, window.FindControl<Border>("BrowserSurfaceArea")!,
            window.FindControl<Border>("BrowserHeader")!);
    }

    private static void AssertShownBelowHeader(Window window, Border area, Border header, FakeSurface surface)
    {
        Assert.Same(surface.Page, area.Child);
        Assert.True(surface.Page.IsEffectivelyVisible);
        Assert.True(surface.Page.Bounds.Height > 0 && surface.Page.Bounds.Width > 0, $"page bounds {surface.Page.Bounds}");
        var headerBottom = header.TranslatePoint(new Point(0, header.Bounds.Height), window)!.Value.Y;
        var pageTop = surface.Page.TranslatePoint(new Point(0, 0), window)!.Value.Y;
        Assert.True(pageTop >= headerBottom, $"page top {pageTop} above header bottom {headerBottom}");
    }

    [AvaloniaFact]
    public void SelectedSurfaceIsShownBelowHeaderAndFollowsTabsAndChats()
    {
        var (window, vm, runtime, area, header) = Open();
        try
        {
            Layout(window);
            Assert.Null(area.Child);
            var first = vm.OpenSimulatedBrowserPreview("https://example.test/a")!;
            Layout(window);
            var a = Assert.Single(runtime.Created);
            AssertShownBelowHeader(window, area, header, a);
            Load(a, "https://example.test/a");
            Layout(window);
            AssertShownBelowHeader(window, area, header, a);

            vm.OpenSimulatedBrowserPreview("https://example.test/b");
            Layout(window);
            var b = runtime.Created[1];
            AssertShownBelowHeader(window, area, header, b);
            Assert.Null(a.Page.Parent);
            Assert.False(a.Visible);

            vm.ActivatePreviewTab(first);
            Layout(window);
            AssertShownBelowHeader(window, area, header, a);
            Assert.Null(b.Page.Parent);

            var one = vm.Selected!;
            vm.Selected = new("two", "two", "", "");
            Layout(window);
            Assert.Null(area.Child);
            Assert.Null(a.Page.Parent);
            Assert.False(a.Visible);

            vm.Selected = one;
            vm.ActivatePreviewTab(first);
            Layout(window);
            AssertShownBelowHeader(window, area, header, a);
            Assert.Equal(2, runtime.Created.Count);
            Assert.All(runtime.Created, s => Assert.Equal(0, s.DisposeCount));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void FailureCloseAndShutdownRemoveTheSurface()
    {
        var (window, vm, runtime, area, header) = Open();
        try
        {
            vm.OpenSimulatedBrowserPreview("https://example.test/a");
            Layout(window);
            var a = Assert.Single(runtime.Created);
            AssertShownBelowHeader(window, area, header, a);

            a.Navigations[0].Report(BrowserState.Crashed);
            Layout(window);
            Assert.Null(area.Child);
            Assert.Null(a.Page.Parent);
            Assert.Equal(1, a.DisposeCount);
            Assert.True(window.FindControl<Button>("BrowserRetry")!.IsEffectivelyEnabled);
            Assert.True(header.IsEffectivelyVisible);

            vm.RetryBrowser();
            Layout(window);
            var retried = runtime.Created[1];
            AssertShownBelowHeader(window, area, header, retried);

            vm.CloseBrowser();
            Layout(window);
            Assert.Null(area.Child);
            Assert.Null(retried.Page.Parent);
            Assert.Equal(1, retried.DisposeCount);

            vm.OpenSimulatedBrowserPreview("https://example.test/c");
            Layout(window);
            var c = runtime.Created[2];
            Load(c, "https://example.test/c");
            Layout(window);
            AssertShownBelowHeader(window, area, header, c);

            window.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.Null(area.Child);
            Assert.Null(c.Page.Parent);
            Assert.Equal(1, c.DisposeCount);
            Assert.Null(vm.Browsers);
        }
        finally { if (window.IsVisible) window.Close(); }
    }
}
