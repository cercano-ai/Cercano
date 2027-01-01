using Xunit;

namespace Cercano.Desktop.WindowTests;

// Synthetic exceptions only: each updater process operation gets its own fixed reason,
// with at most a numeric error code and never the exception message or a path.
public class UpdatePreflightIoTests
{
    private const string Secret = "/Users/private-person/secret-folder/conversations.db";

    [Theory]
    [InlineData("StartProcess", "The updater process could not be started.")]
    [InlineData("CloseInput", "The updater input could not be closed.")]
    [InlineData("ReadProgress", "The updater progress output could not be read.")]
    [InlineData("ReadResult", "The updater result could not be read.")]
    [InlineData("WaitForExit", "The updater process could not be waited for.")]
    [InlineData("None", "A required file could not be read or written.")]
    public void IoFailureNamesTheOperation(string name, string reason)
    {
        var operation = Enum.Parse<UpdateOperation>(name);
        var failure = UpdateFailure.From(new IOException(Secret), UpdateStep.Preflight, operation);
        Assert.Equal((UpdateStep.Preflight, reason, (int?)null), (failure.Step, failure.Reason, failure.ExitCode));
        Assert.DoesNotContain("private", failure.Details);
    }

    [Fact]
    public void MissingFileIsDistinctFromGenericIo()
    {
        foreach (var error in new IOException[] { new FileNotFoundException(Secret, Secret), new DirectoryNotFoundException(Secret) })
        {
            Assert.Equal("A required file or folder was not found.", UpdateFailure.From(error, UpdateStep.Validation).Reason);
            var started = UpdateFailure.From(error, UpdateStep.Preflight, UpdateOperation.StartProcess);
            Assert.Equal("The updater process could not be started because a required file or folder was not found.", started.Reason);
            Assert.DoesNotContain("private", started.Details);
        }
    }

    [Theory]
    [InlineData(32, " (error 32)")]                          // Unix errno, e.g. broken pipe
    [InlineData(unchecked((int)0x8007006D), " (error 109)")] // Win32 error wrapped in an HRESULT
    [InlineData(unchecked((int)0x80131620), "")]             // generic COR_E_IO carries no information
    [InlineData(0, "")]
    public void OnlyMeaningfulNumericCodesAreKept(int hresult, string suffix)
    {
        var failure = UpdateFailure.From(new IOException(Secret, hresult), UpdateStep.Preflight, UpdateOperation.CloseInput);
        Assert.Equal("The updater input could not be closed" + suffix + ".", failure.Reason);
        Assert.Null(failure.ExitCode);
    }

    [Fact]
    public void ExistingMappingsAndPassThroughAreUnchanged()
    {
        var exit = new UpdateFailure(UpdateStep.DesktopBuild, "Synthetic.", 3);
        Assert.Same(exit, UpdateFailure.From(exit, UpdateStep.Preflight, UpdateOperation.ReadProgress));
        Assert.Equal("Python 3 could not be started. Check that python3 is installed.",
            UpdateFailure.From(new System.ComponentModel.Win32Exception(2), UpdateStep.Preflight, UpdateOperation.StartProcess).Reason);
        Assert.Equal("Permission was denied for a required file.",
            UpdateFailure.From(new UnauthorizedAccessException(Secret), UpdateStep.Preflight, UpdateOperation.StartProcess).Reason);
        Assert.Equal("A required file could not be read or written.",
            UpdateFailure.From(new IOException(Secret), UpdateStep.Agent).Reason);
        Assert.Equal("A required file had unexpected content.",
            UpdateFailure.From(new InvalidDataException(Secret), UpdateStep.Validation, UpdateOperation.ReadResult).Reason);
    }

    [Fact]
    public async Task FailedOperationIsRecordedAndSuccessClearsIt()
    {
        var output = new UpdateOutput();
        Assert.Equal(UpdateOperation.None, output.Operation);
        await UpdateLaunch.During(output, UpdateOperation.CloseInput, () => Task.CompletedTask);
        Assert.Equal(UpdateOperation.None, output.Operation);
        var error = await Assert.ThrowsAsync<IOException>(() => UpdateLaunch.During(output,
            UpdateOperation.ReadProgress, () => Task.FromException(new IOException(Secret, 32))));
        Assert.Equal(UpdateOperation.ReadProgress, output.Operation);
        Assert.Equal("The updater progress output could not be read (error 32).",
            UpdateFailure.From(error, output.Step, output.Operation).Reason);
    }
}
