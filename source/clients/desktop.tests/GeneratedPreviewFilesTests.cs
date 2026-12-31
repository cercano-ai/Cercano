using System.Runtime.InteropServices;
using System.Text;
using Xunit;

namespace Cercano.Desktop.Tests;

public sealed class GeneratedPreviewFilesTests : IDisposable
{
    private readonly string temp = PhysicalPath(Directory.CreateTempSubdirectory("cercano-preview-files-").FullName);
    private string Workspace => Path.Combine(temp, "workspace");

    public GeneratedPreviewFilesTests() => Directory.CreateDirectory(Workspace);

    [Fact]
    public void SnapshotsDeclaredFilesIntoPolicyAndIgnoresLaterDiskChanges()
    {
        Write("index.html", "<link href=\"style.css\"><script src=\"secret.js\"></script>");
        Write("style.css", "body{}");
        Write("assets/logo.png", "png");
        Write("secret.js", "undeclared");

        Assert.True(Create(["index.html", "style.css", "assets/logo.png"], "index.html", out var policy, out var reason), reason);
        using (policy)
        {
            Write("style.css", "changed on disk");
            var css = policy!.Evaluate(policy.Origin + "/style.css", "GET", PreviewRequestKind.Subresource, null);
            Assert.Equal(PreviewDecisionKind.ServeLocal, css.Kind);
            Assert.Equal("body{}", Encoding.UTF8.GetString(css.Resource!.GetContent()));
            Assert.Equal("image/png", policy.Evaluate(policy.Origin + "/assets/logo.png", "GET", PreviewRequestKind.Subresource, null).Resource?.MimeType);
            // Referenced by page content but not declared: never authorized.
            Assert.False(policy.Evaluate(policy.Origin + "/secret.js", "GET", PreviewRequestKind.Subresource, null).Allowed);
        }
    }

    [Theory]
    [InlineData("../outside.html")]
    [InlineData("a/../index.html")]
    [InlineData("./index.html")]
    [InlineData("/index.html")]
    [InlineData("a//index.html")]
    [InlineData(@"a\index.html")]
    [InlineData("C:/index.html")]
    [InlineData("%2e%2e/index.html")]
    [InlineData("~/index.html")]
    [InlineData(".hidden.html")]
    [InlineData("CON.html")]
    [InlineData("lpt1.css")]
    [InlineData("index.html?x")]
    [InlineData("index.html#x")]
    [InlineData("index.exe")]
    [InlineData("index.md")]
    [InlineData("noextension")]
    [InlineData("")]
    public void RefusesUnsafeOrUntypedNames(string name)
    {
        Write("index.html", "ok");
        Assert.False(Create(["index.html", name], "index.html", out var policy, out _));
        Assert.Null(policy);
    }

    [Fact]
    public void RefusesDuplicatesCaseAliasesMissingEntryAndUndeclaredEntry()
    {
        Write("index.html", "ok");
        Write("other.html", "ok");
        Assert.False(Create(["index.html", "INDEX.html"], "index.html", out _, out _));
        Assert.False(Create(["index.html", "index.html"], "index.html", out _, out _));
        Assert.False(Create(["index.html"], "other.html", out _, out _));
        Assert.False(Create(["index.html", "missing.css"], "index.html", out _, out _));
        Write("style.css", "x");
        Assert.False(Create(["style.css"], "style.css", out _, out _));
        Assert.False(Create([], "index.html", out _, out _));
    }

    [Fact]
    public void RefusesNonExplicitOrRelativeWorkspace()
    {
        Write("index.html", "ok");
        Assert.False(GeneratedPreviewFiles.TryCreatePolicy("", ["index.html"], "index.html", null, default, out _, out _));
        Assert.False(GeneratedPreviewFiles.TryCreatePolicy("workspace", ["index.html"], "index.html", null, default, out _, out _));
        Assert.False(GeneratedPreviewFiles.TryCreatePolicy(Path.Combine(Workspace, "..", "workspace"), ["index.html"], "index.html", null, default, out _, out _));
    }

    [Fact]
    public void EnforcesPerFileTotalAndCountLimits()
    {
        Write("index.html", new string('a', 10));
        Write("big.css", new string('b', 11));
        Write("ok.css", new string('c', 10));
        var limits = new GeneratedPreviewLimits(MaxResources: 2, MaxResourceBytes: 10, MaxTotalBytes: 15);
        Assert.False(Create(["index.html", "big.css"], "index.html", out _, out _, limits));
        Assert.False(Create(["index.html", "ok.css"], "index.html", out _, out _, limits));
        Assert.False(Create(["index.html", "ok.css", "big.css"], "index.html", out _, out _, limits with { MaxTotalBytes = 100 }));
        Assert.True(Create(["index.html", "ok.css"], "index.html", out var policy, out var reason, limits with { MaxTotalBytes = 20 }), reason);
        policy!.Dispose();
    }

    [Fact]
    public void RefusesSymlinksHardLinksDirectoriesAndFifos()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        Write("index.html", "ok");
        var outside = Directory.CreateDirectory(Path.Combine(temp, "outside"));
        var outsideFile = Path.Combine(outside.FullName, "data.css");
        File.WriteAllText(outsideFile, "synthetic outside");
        File.CreateSymbolicLink(Path.Combine(Workspace, "leaf.css"), outsideFile);
        Directory.CreateSymbolicLink(Path.Combine(Workspace, "linked"), outside.FullName);
        Assert.Equal(0, Link(outsideFile, Path.Combine(Workspace, "hard.css")));
        Directory.CreateDirectory(Path.Combine(Workspace, "dir.css"));
        Assert.Equal(0, MkFifo(Path.Combine(Workspace, "pipe.css"), 0x180));
        var linkedRoot = Path.Combine(temp, "linked-root");
        Directory.CreateSymbolicLink(linkedRoot, Workspace);

        foreach (var name in new[] { "leaf.css", "linked/data.css", "hard.css", "dir.css", "pipe.css" })
            Assert.False(Create(["index.html", name], "index.html", out _, out _), name);
        Assert.False(GeneratedPreviewFiles.TryCreatePolicy(linkedRoot, ["index.html"], "index.html", null, default, out _, out _));
        Assert.True(Create(["index.html"], "index.html", out var policy, out _));
        policy!.Dispose();
    }

    [Fact]
    public async Task HonorsCancellation()
    {
        Write("index.html", "ok");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            GeneratedPreviewFiles.CreatePolicyAsync(Workspace, ["index.html"], "index.html", null, new CancellationToken(canceled: true)));
    }

    private bool Create(string[] names, string entry, out GeneratedPreviewPolicy? policy, out string reason, GeneratedPreviewLimits? limits = null) =>
        GeneratedPreviewFiles.TryCreatePolicy(Workspace, names, entry, limits, default, out policy, out reason);

    private void Write(string relative, string text)
    {
        var path = Path.Combine(Workspace, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static string PhysicalPath(string path)
    {
        if (OperatingSystem.IsWindows()) return path;
        var volume = Path.GetPathRoot(path)!;
        return path[volume.Length..].Split('/').Aggregate(volume, (parent, name) =>
        {
            var dir = new DirectoryInfo(Path.Combine(parent, name));
            return dir.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? dir.FullName;
        });
    }

    [DllImport("libc", EntryPoint = "mkfifo")]
    private static extern int MkFifo(string path, uint mode);
    [DllImport("libc", EntryPoint = "link")]
    private static extern int Link(string existing, string created);

    public void Dispose() => Directory.Delete(temp, recursive: true);
}
