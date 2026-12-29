using Xunit;

namespace Cercano.Desktop.Tests;

public sealed class ParseTargetTests
{
    [Theory]
    [InlineData("--dev-host", "--observe")]
    [InlineData("--observe", "--dev-host")]
    [InlineData("--dev-host", "--daylight", "--observe")]
    [InlineData("--observe", "--daylight", "--dev-host")]
    [InlineData("--dev-host", "--unknown-option")]
    public void BareDevHostRejectsObserveAndUnknownOptions(params string[] args)
    {
        (string? Address, string? Host, bool Observe, bool Latest) target = default;
        var error = Record.Exception(() => { target = DesktopApp.ParseTarget(args); });
        if (error is null)
            Assert.Fail($"Expected ArgumentException; returned (Address: {target.Address ?? "null"}, " +
                        $"Host: {target.Host ?? "null"}, Observe: {target.Observe}, Latest: {target.Latest}).");
        Assert.IsType<ArgumentException>(error);
    }

    [Theory]
    [InlineData("--dev-host")]
    [InlineData("--dev-host", "--daylight")]
    [InlineData("--daylight", "--dev-host")]
    public void BareDevHostSelectsLatestWithOrWithoutDaylight(params string[] args) =>
        Assert.Equal((null, null, false, true), DesktopApp.ParseTarget(args));

    [Theory]
    [InlineData("--dev-host=file", "--observe")]
    [InlineData("--dev-host", "file", "--observe")]
    public void ExplicitDevHostAllowsObserve(params string[] args) =>
        Assert.Equal((null, "file", true, false), DesktopApp.ParseTarget(args));
}
