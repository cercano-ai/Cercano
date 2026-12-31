using System.Text;
using Xunit;

namespace Cercano.Desktop.Tests;

// An authorized workspace .html link renders in an isolated generated preview in the browser
// pane under BrowserBeta (never ordinary Navigate), and keeps the raw-text document tab otherwise.
// Offline: synthetic temp file, fake browser surface, injected opener. No engine, network or launch.
public sealed class HtmlLinkPreviewTests
{
    private const string Html = "<!doctype html><html><body><h1>Synthetic</h1></body></html>";

    private sealed class FakeSurface : IBrowserSurface, IBrowserNavigation, IHtmlPreviewSurface
    {
        public List<Uri> Navigations { get; } = [];
        public List<GeneratedPreviewPolicy> Policies { get; } = [];
        public Action<BrowserState>? Report { get; private set; }
        public bool Disposed { get; private set; }
        public void SetVisible(bool visible) { }
        public void Navigate(Uri destination, Action<BrowserState> report) => Navigations.Add(destination);
        public void Navigate(Uri destination, Action<BrowserState> report, Action<Uri> committed) => Navigations.Add(destination);
        public void NavigateHtml(GeneratedPreviewPolicy policy, Action<BrowserState> report)
        {
            Policies.Add(policy);
            Report = report;
        }
        public void Command(int action) { }
        public void Dispose() => Disposed = true;
    }

    // A surface that only supports ordinary navigation: local previews must fail closed on it.
    private sealed class PlainSurface : IBrowserSurface
    {
        public List<Uri> Navigations { get; } = [];
        public void SetVisible(bool visible) { }
        public void Navigate(Uri destination, Action<BrowserState> report) => Navigations.Add(destination);
        public void Dispose() { }
    }

    private sealed class Fixture : IDisposable
    {
        public readonly DirectoryInfo Home = Directory.CreateTempSubdirectory("cercano-html-link-");
        public readonly string Folder;
        public readonly WorkspaceViewModel Vm = new() { Selected = new("one", "one", "", "") };
        public readonly TranscriptRow Row = new("row", TranscriptKind.Assistant, "[page](page.html)");
        public readonly List<Uri> Opened = [];
        public readonly List<FakeSurface> Created = [];
        public readonly List<(string Folder, string Reference)> ReaderCalls = [];

        public Fixture(bool beta = true, bool browsers = true, string name = "page.html", string text = Html)
        {
            Folder = PhysicalFolder(Home);
            File.WriteAllText(Path.Combine(Folder, name), text);
            Vm.Transcript.Append(Row);
            Vm.Transcript.DevWorkDir = Folder;
            Vm.MarkdownLinkOpener = url => { Opened.Add(url); return Task.CompletedTask; };
            if (browsers)
                Vm.Browsers = new BrowserTabs((_, _) => { var s = new FakeSurface(); Created.Add(s); return s; });
            Vm.BrowserBeta = beta;
            Vm.MarkdownDocumentReader = (f, reference, token) =>
            {
                ReaderCalls.Add((f, reference));
                return WorkspaceDocument.ReadAsync(f, reference, token);
            };
        }

        public void Dispose()
        {
            Vm.ShutdownBrowsers();
            Home.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task HtmlLinkPreview_WorkspaceHtmlOpensInBrowserPaneNotRawText()
    {
        using var f = new Fixture();

        await f.Vm.OpenMarkdownLinkAsync(f.Row, "page.html");

        Assert.Equal((f.Folder, "page.html"), Assert.Single(f.ReaderCalls));
        Assert.Empty(f.Opened);
        Assert.True(f.Vm.ShowingBrowserPreview,
            $"Expected browser preview; got document preview={f.Vm.ShowingDocumentPreview}, " +
            $"raw text='{f.Vm.PreviewDocument?.Document.Text}', surfaces={f.Created.Count}");
        Assert.False(f.Vm.ShowingDocumentPreview);
        var surface = Assert.Single(f.Created);
        // Never ordinary navigation; exactly one generated preview.
        Assert.Empty(surface.Navigations);
        var policy = Assert.Single(surface.Policies);

        // Contents: exactly the already-read text at a synthetic index.html.
        Assert.EndsWith(GeneratedPreviewPolicy.SyntheticSuffix, policy.Host);
        Assert.Equal(policy.Origin + "/index.html", policy.EntryUrl);
        var served = policy.Evaluate(policy.EntryUrl, "GET", PreviewRequestKind.Document, null);
        Assert.Equal(PreviewDecisionKind.ServeLocal, served.Kind);
        Assert.Equal("text/html", served.Resource!.MimeType);
        Assert.Equal(Html, Encoding.UTF8.GetString(served.Resource.GetContent()));
        Assert.Equal(PreviewDecisionKind.Deny,
            policy.Evaluate(policy.Origin + "/page.html", "GET", PreviewRequestKind.Document, null).Kind);

        // No filesystem path in any URL or label.
        Assert.DoesNotContain(f.Folder, policy.EntryUrl, StringComparison.Ordinal);
        Assert.DoesNotContain("page", policy.EntryUrl, StringComparison.Ordinal);
        var tab = Assert.Single(f.Vm.PreviewTabs);
        Assert.Null(tab.Reference);
        Assert.DoesNotContain(f.Folder, tab.Name, StringComparison.Ordinal);
        Assert.StartsWith(WorkspaceViewModel.LocalPreviewLabel, tab.Name);
        Assert.Equal(WorkspaceViewModel.LocalPreviewLabel, f.Vm.BrowserOrigin);
    }

    [Fact]
    public async Task HtmlLinkPreview_IsIsolatedFromOriginExternalAndAgentActions()
    {
        using var f = new Fixture();
        await f.Vm.OpenMarkdownLinkAsync(f.Row, "page.html");
        var surface = Assert.Single(f.Created);
        var policy = Assert.Single(surface.Policies);
        surface.Report!(BrowserState.Ready);

        // Offline policy: navigation away, network and launches are denied; no grants.
        Assert.Empty(policy.Grants);
        Assert.Equal(PreviewDecisionKind.Deny,
            policy.Evaluate("https://example.com/", "GET", PreviewRequestKind.Document, null).Kind);
        Assert.Equal(PreviewDecisionKind.Deny,
            policy.Evaluate("https://example.com/a.js", "GET", PreviewRequestKind.Subresource, null).Kind);
        Assert.Equal(PreviewDecisionKind.Deny,
            policy.Evaluate("file:///etc/passwd", "GET", PreviewRequestKind.Subresource, null).Kind);
        Assert.Equal(PreviewDecisionKind.Deny,
            policy.Evaluate(policy.EntryUrl, "GET", PreviewRequestKind.Popup, null).Kind);

        // No committed origin, external open, history, navigation or agent control.
        Assert.Equal("Loaded", f.Vm.BrowserStatus);
        Assert.False(f.Vm.CanOpenBrowserExternally);
        Assert.False(f.Vm.CanGoBackBrowser);
        Assert.False(f.Vm.CommandBrowser(BrowserCommand.Reload));
        Assert.False(f.Vm.NavigateSimulatedBrowser("https://example.com/"));
        Assert.Null(f.Vm.BrowserControlTarget("task"));
        Assert.False(f.Vm.ShowBrowserAgentControls);
        Assert.Empty(surface.Navigations);
        await f.Vm.OpenBrowserExternallyAsync();
        Assert.Empty(f.Opened);

        // A second preview gets its own synthetic origin and surface.
        await f.Vm.OpenMarkdownLinkAsync(f.Row, "page.html");
        Assert.Equal(2, f.Created.Count);
        Assert.NotEqual(policy.Host, Assert.Single(f.Created[1].Policies).Host);
    }

    [Fact]
    public async Task HtmlLinkPreview_PolicySurvivesRetryAndIsDisposedOnCloseAndShutdown()
    {
        using var f = new Fixture();
        await f.Vm.OpenMarkdownLinkAsync(f.Row, "page.html");
        var first = Assert.Single(f.Created);
        var policy = Assert.Single(first.Policies);

        first.Report!(BrowserState.Crashed);
        Assert.True(first.Disposed);
        Assert.False(policy.IsDisposed);
        Assert.True(f.Vm.CanRetryBrowser);
        f.Vm.RetryBrowser();
        Assert.Equal(2, f.Created.Count);
        Assert.Same(policy, Assert.Single(f.Created[1].Policies));
        Assert.Empty(f.Created[1].Navigations);
        // A stale report from the crashed surface is ignored.
        first.Report!(BrowserState.Failed);
        Assert.False(policy.IsDisposed);

        f.Vm.CloseBrowser();
        Assert.True(policy.IsDisposed);
        Assert.True(f.Created[1].Disposed);
        Assert.False(f.Vm.ShowingBrowserPreview);

        await f.Vm.OpenMarkdownLinkAsync(f.Row, "page.html");
        var second = Assert.Single(f.Created[2].Policies);
        f.Vm.ShutdownBrowsers();
        Assert.True(second.IsDisposed);
        Assert.True(f.Created[2].Disposed);
    }

    [Fact]
    public async Task HtmlLinkPreview_SurfaceWithoutHtmlSupportFailsClosed()
    {
        using var f = new Fixture(browsers: false);
        var plain = new List<PlainSurface>();
        f.Vm.Browsers = new BrowserTabs((_, _) => { var s = new PlainSurface(); plain.Add(s); return s; });

        await f.Vm.OpenMarkdownLinkAsync(f.Row, "page.html");

        Assert.Empty(Assert.Single(plain).Navigations);
        Assert.True(f.Vm.ShowingBrowserPreview);
        Assert.Equal(BrowserState.Failed, f.Vm.Browsers!.State("one", f.Vm.PreviewTabs[0]));
        Assert.Empty(f.Opened);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task HtmlLinkPreview_WithoutBetaOrBrowsersKeepsDocumentFallback(bool beta, bool browsers)
    {
        using var f = new Fixture(beta, browsers);

        await f.Vm.OpenMarkdownLinkAsync(f.Row, "page.html");

        Assert.Single(f.ReaderCalls);
        Assert.Empty(f.Created);
        Assert.Empty(f.Opened);
        Assert.False(f.Vm.ShowingBrowserPreview);
        Assert.True(f.Vm.ShowingDocumentPreview);
        Assert.Equal(Html, f.Vm.PreviewDocument!.Document.Text);
    }

    [Fact]
    public async Task HtmlLinkPreview_NonHtmlAndMissingFilesKeepExistingRouting()
    {
        using var f = new Fixture(name: "notes.txt", text: "plain");

        await f.Vm.OpenMarkdownLinkAsync(f.Row, "notes.txt");
        Assert.Empty(f.Created);
        Assert.True(f.Vm.ShowingDocumentPreview);

        await f.Vm.OpenMarkdownLinkAsync(f.Row, "missing.html");
        Assert.Empty(f.Created);
        Assert.Equal("plain", f.Vm.PreviewDocument!.Document.Text);
    }

    private static string PhysicalFolder(DirectoryInfo folder) =>
        folder.ResolveLinkTarget(returnFinalTarget: true)?.FullName ??
        (folder.Parent is { } parent ? Path.Combine(PhysicalFolder(parent), folder.Name) : folder.FullName);
}
