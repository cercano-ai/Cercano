using System.Runtime.InteropServices;
using Xunit;

namespace Cercano.Desktop.Tests;

public sealed class WorkspaceDocumentTests : IDisposable
{
    // macOS often spells the temp directory through /var (a system symlink).
    // Use the physical path so link tests specifically exercise our synthetic links.
    private readonly string temp = PhysicalPath(Directory.CreateTempSubdirectory("cercano-document-").FullName);
    private string Workspace => System.IO.Path.Combine(temp, "workspace");

    [Theory]
    [InlineData("docs/notes.MD", "", null, true)]
    [InlineData("docs/notes.markdown", "#L42-L55", 42, true)]
    [InlineData("docs/wide name.cs", "#L42", 42, false)]
    [InlineData("docs/options.toml", ":42", 42, false)]
    [InlineData("docs/plain.txt", "", null, false)]
    public async Task ReadsWholeDocumentAndReturnsRelativePath(string path, string suffix, int? line, bool markdown)
    {
        const string text = "# Notes\r\n\tHello, 世界\n";
        var file = Inside(path);
        File.WriteAllText(file, text, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        Assert.Equal(new WorkspaceDocument(path, text, line, markdown), await Read(path + suffix));
    }

    [Fact]
    public async Task NormalizesRelativeSeparatorsAndHandlesEmptyText()
    {
        File.WriteAllText(Inside("docs/empty.txt"), "");
        Assert.Equal(new WorkspaceDocument("docs/empty.txt", "", null, false), await Read(@"docs\empty.txt"));
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData(@"..\outside.txt")]
    [InlineData("a/../ok.txt")]
    [InlineData("./ok.txt")]
    [InlineData("a//ok.txt")]
    [InlineData("/ok.txt")]
    [InlineData(@"\ok.txt")]
    [InlineData(@"\\server\share\ok.txt")]
    [InlineData(@"\\?\C:\ok.txt")]
    [InlineData("C:/ok.txt")]
    [InlineData("C:ok.txt")]
    [InlineData("https://example.invalid/ok.txt")]
    [InlineData("file:///ok.txt")]
    [InlineData("~/ok.txt")]
    [InlineData("%2e%2e/outside.txt")]
    [InlineData("ok.txt?query")]
    [InlineData("ok.txt\0")]
    [InlineData("CON.txt")]
    [InlineData("COM¹.txt")]
    [InlineData("docs./ok.txt")]
    [InlineData("ok.txt:stream")]
    [InlineData("ok.txt:0")]
    [InlineData("ok.txt:+1")]
    [InlineData("ok.txt#L-1")]
    [InlineData("ok.txt#L1-L0")]
    [InlineData("ok.txt#L55-L42")]
    [InlineData("ok.txt#L42-L")]
    [InlineData("ok.txt#L2147483648")]
    [InlineData("ok.txt#L1:2")]
    [InlineData("ok.txt#section")]
    [InlineData("ok.txt#")]
    public async Task RejectsUnsafeReferencesAndMalformedAnchors(string reference)
    {
        File.WriteAllText(Inside("ok.txt"), "valid");
        File.WriteAllText(System.IO.Path.Combine(temp, "outside.txt"), "synthetic outside text");
        Assert.Null(await Read(reference));
    }

    [Fact]
    public async Task RequiresAnExplicitWorkspaceAndARegularSupportedFile()
    {
        var fullPath = Inside("good.md");
        File.WriteAllText(fullPath, "# Valid");
        File.WriteAllText(Inside("text.bin"), "text, but not a supported extension");
        Directory.CreateDirectory(Inside("directory.md"));
        Assert.Null(await Read(fullPath));
        Assert.Null(await Read("missing.md"));
        Assert.Null(await Read("text.bin"));
        Assert.Null(await Read("directory.md"));
        Assert.Null(await WorkspaceDocument.ReadAsync("", "good.md", default));
        Assert.Null(await WorkspaceDocument.ReadAsync("workspace", "good.md", default));
        Assert.Null(await WorkspaceDocument.ReadAsync(System.IO.Path.Combine(Workspace, "..", "workspace"), "good.md", default));
    }

    [Fact]
    public async Task RejectsBinaryInvalidUtf8AndOversizedText()
    {
        File.WriteAllBytes(Inside("nul.txt"), [(byte)'a', 0, (byte)'b']);
        File.WriteAllBytes(Inside("control.txt"), [(byte)'a', 0x1b, (byte)'b']);
        File.WriteAllBytes(Inside("invalid.txt"), [0xef, 0xbb, 0xbf, 0xc3, 0x28]);
        var atLimit = new string('x', 256 * 1024);
        File.WriteAllText(Inside("limit.txt"), atLimit);
        File.WriteAllText(Inside("oversized.txt"), atLimit + "x");
        Assert.Null(await Read("nul.txt"));
        Assert.Null(await Read("control.txt"));
        Assert.Null(await Read("invalid.txt"));
        Assert.Equal(atLimit, (await Read("limit.txt"))?.Text);
        Assert.Null(await Read("oversized.txt"));
    }

    [Fact]
    public async Task DoesNotFollowLinksInTheLeafWorkspaceOrAnyAncestor()
    {
        // Symlink creation on Windows can require privileges unavailable to the test runner.
        if (OperatingSystem.IsWindows()) return;
        var outside = Directory.CreateDirectory(System.IO.Path.Combine(temp, "outside"));
        var outsideFile = System.IO.Path.Combine(outside.FullName, "data.txt");
        File.WriteAllText(outsideFile, "synthetic outside text");
        File.WriteAllText(Inside("data.txt"), "inside");
        File.CreateSymbolicLink(Inside("leaf.txt"), outsideFile);
        Directory.CreateSymbolicLink(Inside("directory"), outside.FullName);
        var linkedRoot = System.IO.Path.Combine(temp, "linked-root");
        Directory.CreateSymbolicLink(linkedRoot, outside.FullName);
        var linkedAncestor = System.IO.Path.Combine(temp, "linked-ancestor");
        Directory.CreateSymbolicLink(linkedAncestor, temp);

        Assert.Null(await Read("leaf.txt"));
        Assert.Null(await Read("directory/data.txt"));
        Assert.Null(await WorkspaceDocument.ReadAsync(linkedRoot, "data.txt", default));
        Assert.Null(await WorkspaceDocument.ReadAsync(System.IO.Path.Combine(linkedAncestor, "outside"), "data.txt", default));
        Assert.Equal("inside", (await Read("data.txt"))?.Text);
    }

    [Fact]
    public async Task RejectsFifoWithoutWaitingForAWriter()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        Assert.Equal(0, MkFifo(Inside("pipe.txt"), 0x180)); // 0600
        Assert.Null(await Read("pipe.txt").WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task HonorsCancellation()
    {
        File.WriteAllText(Inside("ok.txt"), "valid");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            WorkspaceDocument.ReadAsync(Workspace, "ok.txt", new CancellationToken(canceled: true)));
    }

    private Task<WorkspaceDocument?> Read(string reference) => WorkspaceDocument.ReadAsync(Workspace, reference, default);

    private string Inside(string relative)
    {
        var path = System.IO.Path.Combine(Workspace, relative);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        return path;
    }

    private static string PhysicalPath(string path)
    {
        if (OperatingSystem.IsWindows()) return path;
        var volume = System.IO.Path.GetPathRoot(path)!;
        return path[volume.Length..].Split('/').Aggregate(volume, (parent, name) =>
        {
            var dir = new DirectoryInfo(System.IO.Path.Combine(parent, name));
            return dir.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? dir.FullName;
        });
    }

    [DllImport("libc", EntryPoint = "mkfifo")]
    private static extern int MkFifo(string path, uint mode);

    public void Dispose() => Directory.Delete(temp, recursive: true);
}
