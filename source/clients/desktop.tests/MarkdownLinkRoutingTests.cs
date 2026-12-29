using Xunit;

namespace Cercano.Desktop.Tests;

public sealed class MarkdownLinkRoutingTests
{
    [Fact]
    public void ReportedFileUriImageKeepsAltAndDestination()
    {
        const string uri = "file:///tmp/cercano-plan-disclosures.svg";
        const string alt = "Approval prompt design comparison";
        var run = Assert.Single(MarkdownText.ParseInlines($"![{alt}]({uri})"));
        Assert.True(run.Image);
        Assert.Equal(alt, run.Text);
        Assert.Equal(uri, run.Url);
    }

    [Fact]
    public async Task ExplicitHttpsUsesInjectedOpenerOnlyOnClick()
    {
        var (vm, row) = Workspace();
        var opened = new List<Uri>();
        vm.MarkdownLinkOpener = url => { opened.Add(url); return Task.CompletedTask; };
        Assert.Empty(opened);
        await vm.OpenMarkdownLinkAsync(row, "https://example.invalid/docs?q=1#intro");
        Assert.Equal("https://example.invalid/docs?q=1#intro", Assert.Single(opened).AbsoluteUri);
        Assert.Empty(vm.PreviewTabs);
    }

    [Theory]
    [InlineData("http://example.invalid")]
    [InlineData("https:example.invalid")]
    [InlineData("https://user@example.invalid")]
    [InlineData("https://example.invalid\\path")]
    [InlineData("//example.invalid/x.md")]
    [InlineData("file://server/share/x.md")]
    [InlineData("file:////server/share/x.md")]
    [InlineData("file:///tmp/%2e%2e/x.md")]
    [InlineData("file:///tmp/a%2fx.md")]
    [InlineData("file:///tmp/a%00.md")]
    [InlineData("file:///tmp/x.md?query")]
    [InlineData("javascript:alert(1)")]
    public async Task UnsafeTargetsNeverLaunch(string target)
    {
        var (vm, row) = Workspace();
        vm.MarkdownLinkOpener = _ => throw new Xunit.Sdk.XunitException("Unsafe URL reached opener");
        await vm.OpenMarkdownLinkAsync(row, target);
        Assert.Empty(vm.PreviewTabs);
        Assert.Contains("Could not open", vm.Status);
    }

    [Theory]
    [InlineData("src/main.cs#L42")]
    [InlineData("src/main.cs#L42-L55")]
    [InlineData("src/main.cs:42")]
    public async Task ForwardsWorkspaceAndOriginalReferenceToReader(string target)
    {
        var (vm, row) = Workspace();
        vm.Transcript.DevWorkDir = Path.GetFullPath("synthetic workspace");
        vm.MarkdownDocumentReader = (folder, reference, _) =>
        {
            Assert.Equal(vm.Transcript.DevWorkDir, folder);
            Assert.Equal(target, reference);
            return Task.FromResult<WorkspaceDocument?>(new("src/main.cs", "// source", 42, false));
        };
        await vm.OpenMarkdownLinkAsync(row, target);
        Assert.True(Assert.Single(vm.PreviewTabs).IsDocument);
        Assert.Equal(42, vm.PreviewDocument!.PendingLine);
    }

    [Fact]
    public async Task SupersededLoadsAndFailuresCannotReplaceCurrentTab()
    {
        var (vm, row) = Workspace();
        vm.Transcript.DevWorkDir = Path.GetFullPath("synthetic workspace");
        var slow = new TaskCompletionSource<WorkspaceDocument?>();
        CancellationToken attempted = default;
        vm.MarkdownDocumentReader = (_, reference, token) =>
        {
            if (reference == "slow.md") { attempted = token; return slow.Task; }
            return Task.FromResult<WorkspaceDocument?>(new(reference, "# Ready", null, true));
        };
        var pending = vm.OpenMarkdownLinkAsync(row, "slow.md");
        await vm.OpenMarkdownLinkAsync(row, "fast.md");
        Assert.True(attempted.IsCancellationRequested);
        var current = Assert.Single(vm.PreviewTabs);
        var status = vm.Status;
        slow.SetException(new IOException("late"));
        await pending;
        Assert.Equal(status, vm.Status);
        Assert.Same(current, Assert.Single(vm.PreviewTabs));

        vm.MarkdownDocumentReader = (_, _, _) => Task.FromResult<WorkspaceDocument?>(null);
        await vm.OpenMarkdownLinkAsync(row, "missing.md");
        Assert.Contains("Could not open workspace document", vm.Status);
        Assert.Same(current, Assert.Single(vm.PreviewTabs));
    }

    [Fact]
    public async Task ChatSwitchCancelsReadAndRestoresItsOwnActiveTab()
    {
        var (vm, row) = Workspace();
        var chat = vm.Selected;
        vm.Transcript.DevWorkDir = Path.GetFullPath("synthetic workspace");
        vm.MarkdownDocumentReader = (_, _, _) => Task.FromResult<WorkspaceDocument?>(new("first.md", "# First", null, true));
        await vm.OpenMarkdownLinkAsync(row, "first.md");
        var first = Assert.Single(vm.PreviewTabs);
        var slow = new TaskCompletionSource<WorkspaceDocument?>();
        CancellationToken attempted = default;
        vm.MarkdownDocumentReader = (_, _, token) => { attempted = token; return slow.Task; };
        var pending = vm.OpenMarkdownLinkAsync(row, "slow.md");
        vm.Selected = new("two", "two", "", "");
        Assert.True(attempted.IsCancellationRequested);
        Assert.Null(vm.PreviewDocument);
        Assert.Empty(vm.PreviewTabs);
        vm.Selected = chat;
        slow.SetResult(new("slow.md", "# Late", null, true));
        await pending;
        Assert.Same(first, Assert.Single(vm.PreviewTabs));
        Assert.Equal("first.md", vm.PreviewDocument!.Document.Path);
    }

    [Fact]
    public async Task BrowserFailureIsVisibleWithoutCreatingTab()
    {
        var (vm, row) = Workspace();
        vm.MarkdownLinkOpener = _ => Task.FromException(new System.ComponentModel.Win32Exception());
        await vm.OpenMarkdownLinkAsync(row, "https://example.invalid");
        Assert.Contains("Could not open", vm.Status);
        Assert.Empty(vm.PreviewTabs);
    }

    [Fact]
    public async Task LocalFilesUseDocumentReaderAndReuseTabsAcrossAnchors()
    {
        var (vm, row) = Workspace();
        var home = Directory.CreateTempSubdirectory("cercano-routing-");
        try
        {
            // On macOS the temp directory can sit beneath the /var symlink.
            var folder = PhysicalFolder(home);
            vm.Transcript.DevWorkDir = folder;
            await File.WriteAllTextAsync(Path.Combine(folder, "sample.cs"), "int first;\nint second;\n");
            await File.WriteAllTextAsync(Path.Combine(folder, "guide.md"), "# Synthetic guide");

            await vm.OpenMarkdownLinkAsync(row, "sample.cs#L1-L2");
            var codeTab = Assert.Single(vm.PreviewTabs);
            Assert.Equal(1, vm.PreviewDocument!.PendingLine);
            Assert.False(vm.PreviewDocument.Document.IsMarkdown);
            await vm.OpenMarkdownLinkAsync(row, "sample.cs:2");
            Assert.Same(codeTab, Assert.Single(vm.PreviewTabs));
            Assert.Equal(2, vm.PreviewDocument!.PendingLine);

            await vm.OpenMarkdownLinkAsync(row, "guide.md");
            Assert.Equal(2, vm.PreviewTabs.Count);
            Assert.True(vm.PreviewDocument!.Document.IsMarkdown);
            Assert.Equal("# Synthetic guide", vm.PreviewDocument.Document.Text);
            vm.ActivatePreviewTab(codeTab);
            Assert.Equal("sample.cs", vm.PreviewDocument!.Document.Path);
        }
        finally { home.Delete(recursive: true); }
    }

    private static string PhysicalFolder(DirectoryInfo folder) =>
        folder.ResolveLinkTarget(returnFinalTarget: true)?.FullName ??
        (folder.Parent is { } parent ? Path.Combine(PhysicalFolder(parent), folder.Name) : folder.FullName);

    private static (WorkspaceViewModel, TranscriptRow) Workspace()
    {
        var vm = new WorkspaceViewModel { Selected = new("one", "one", "", "") };
        var row = new TranscriptRow("row", TranscriptKind.Assistant, "[link](https://example.invalid)");
        vm.Transcript.Append(row);
        return (vm, row);
    }
}
