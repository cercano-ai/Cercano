using Cercano.Desktop;
using Xunit;

namespace Cercano.Desktop.Tests;

public sealed class SetupWizardStorePermissionsTests : IDisposable
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode Readable = OwnerOnly | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("cercano-wizard-permissions-");
    private string StatePath => Path.Combine(root.FullName, "wizard_state.yaml");

    [Fact]
    public void SaveCreatesPrivateStateAndRoundTrips()
    {
        var store = new SetupWizardStore(StatePath);
        store.Save(new SetupWizardState { Preference = "test-only" });

        Assert.Equal("test-only", store.Load()?.Preference);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(OwnerOnly, File.GetUnixFileMode(StatePath));
        Assert.Equal(StatePath, Assert.Single(Directory.GetFileSystemEntries(root.FullName)));
    }

    [Fact]
    public void SaveReplacesExistingFileWithoutModifyingItsOpenInode()
    {
        if (OperatingSystem.IsWindows()) return;
        File.WriteAllText(StatePath, "old synthetic state");
        File.SetUnixFileMode(StatePath, Readable);
        using var oldFile = File.OpenRead(StatePath);
        using var oldReader = new StreamReader(oldFile);
        var store = new SetupWizardStore(StatePath);

        store.Save(new SetupWizardState { Preference = "replacement" });

        Assert.Equal("replacement", store.Load()?.Preference);
        Assert.Equal(OwnerOnly, File.GetUnixFileMode(StatePath));
        Assert.Equal("old synthetic state", oldReader.ReadToEnd());
        Assert.Equal(Readable, File.GetUnixFileMode(oldFile.SafeFileHandle));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SaveReplacesDestinationSymlinkWithoutTouchingTarget(bool targetExists)
    {
        if (OperatingSystem.IsWindows()) return;
        var target = Path.Combine(root.FullName, "synthetic-target.yaml");
        if (targetExists)
        {
            File.WriteAllText(target, "leave this alone");
            File.SetUnixFileMode(target, Readable);
        }
        File.CreateSymbolicLink(StatePath, target);
        var store = new SetupWizardStore(StatePath);

        store.Save(new SetupWizardState { Preference = "replacement" });

        Assert.Null(new FileInfo(StatePath).LinkTarget);
        Assert.Equal(OwnerOnly, File.GetUnixFileMode(StatePath));
        Assert.Equal("replacement", store.Load()?.Preference);
        if (targetExists)
        {
            Assert.Equal("leave this alone", File.ReadAllText(target));
            Assert.Equal(Readable, File.GetUnixFileMode(target));
        }
        else
        {
            Assert.False(File.Exists(target));
        }
    }

    [Fact]
    public void FailedReplacementRemovesTemporaryFile()
    {
        Directory.CreateDirectory(StatePath);
        var store = new SetupWizardStore(StatePath);

        var error = Record.Exception(() => store.Save(SetupWizardState.Fresh()));

        Assert.True(error is IOException or UnauthorizedAccessException, $"Unexpected error: {error}");
        Assert.True(Directory.Exists(StatePath));
        Assert.Equal(StatePath, Assert.Single(Directory.GetFileSystemEntries(root.FullName)));
    }

    public void Dispose() => root.Delete(recursive: true);
}
