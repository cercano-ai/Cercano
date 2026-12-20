using Xunit;

namespace Cercano.Desktop.Tests;

[Collection("Credential environment")]
public sealed class PinnedSessionTests
{
    [Theory]
    [InlineData("--address=localhost:1234", "--dev-host=file")]
    [InlineData("--dev-host=file", "--address=localhost:1234")]
    [InlineData("--dev-host", "--daylight")]
    [InlineData("--dev-host=", "--daylight")]
    [InlineData("--dev-host=file", "--dev-host=other")]
    [InlineData("--dev-host-action=list", "--daylight")]
    public void RejectAmbiguousSelection(string first, string second) =>
        Assert.Throws<ArgumentException>(() => DesktopApp.ParseTarget([first, second]));

    [Fact]
    public void SelectHostWithoutLocalFallback()
    {
        var target = DesktopApp.ParseTarget(["--daylight", "--dev-host", "file"]);
        Assert.Null(target.Address);
        Assert.Equal("file", target.Host);
    }

    private sealed class DisposableHostFactAttribute : FactAttribute
    {
        public DisposableHostFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CERCANO_TEST_DISPOSABLE_SELECTION")))
                Skip = "Requires an isolated, disposable development host selection.";
        }
    }

    [DisposableHostFact]
    public async Task LivePinnedHistoryAfterTransportLoss()
    {
        Assert.Equal("1", Environment.GetEnvironmentVariable("CERCANO_DISABLE_CREDENTIALS"));
        var path = Environment.GetEnvironmentVariable("CERCANO_TEST_DISPOSABLE_SELECTION")!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        using (var first = await AgentSession.AttachPinnedAsync(path, token))
        {
            Assert.True(first.IsPinned);
            await first.ListAsync(token);
        }
        using var resumed = await AgentSession.AttachPinnedAsync(path, token);
        await resumed.ListAsync(token);
        await resumed.ReleaseAsync(token);
    }
}
