using Xunit;

namespace Cercano.Desktop.Tests;

public class CrashReportTests
{
    [Fact]
    public void ReportsContainOnlyDiagnosticMetadataAndRetainFive()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var dir = root.CreateSubdirectory("Cercano/CrashReports");
            var other = Path.Combine(dir.FullName, "desktop-notes.txt");
            File.WriteAllText(other, "keep");
            var error = Assert.Throws<IOException>((Action)(() => throw new IOException("private-chat")));
            error.Data["private-key"] = "private-token";
            var wrapped = new InvalidOperationException("private-args", error);
            CrashReport.Save(root.FullName, wrapped, CrashStage.Waiting);
            var first = Assert.Single(dir.GetFiles(), f => f.FullName != other);
            var text = File.ReadAllText(first.FullName);
            Assert.Contains("Waiting", text);
            Assert.Contains("System.InvalidOperationException", text);
            Assert.Contains("System.IO.IOException", text);
            Assert.Contains(nameof(CrashReportTests), text);
            Assert.Contains(typeof(DesktopApp).Assembly.ManifestModule.ModuleVersionId.ToString(), text);
            Assert.DoesNotContain("private-", text);
            Assert.DoesNotContain(".cs:", text);
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, first.UnixFileMode);
            Thread.Sleep(10);
            for (int i = 0; i < 6; ++i) CrashReport.Save(root.FullName, wrapped, CrashStage.Rendering);
            Assert.False(File.Exists(first.FullName));
            Assert.Equal(5, dir.GetFiles().Count(f => f.FullName != other));
            Assert.Equal("keep", File.ReadAllText(other));
            CrashReport.Save(other, error, CrashStage.Sending); // Unwritable destination must not throw.
        }
        finally { root.Delete(true); }
    }
}
