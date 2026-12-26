using Xunit;

namespace Cercano.Desktop.Tests;

[Collection("Credential environment")]
public sealed class PinnedSessionTests
{
    [Fact]
    public void ExplicitSessionBypassesDiscovery()
    {
        using var env = new AgentSessionTests.CredentialEnvironment("1");
        var target = DesktopApp.ParseTarget(["--session", "saved.json"]);
        Assert.Equal("saved.json", target.Host);
        Assert.Null(target.Address);
        Environment.SetEnvironmentVariable("CERCANO_LAUNCHED_DEVELOPMENT", "1");
        Assert.Throws<InvalidOperationException>(() => DesktopApp.ParseTarget(["--session=saved.json"]));
    }

    [Theory]
    [InlineData("--session=one", "--address=localhost:1234")]
    [InlineData("--session=one", "--dev-host=two")]
    [InlineData("--session=", "--daylight")]
    [InlineData("--installed-state=/tmp", "--session=one")]
    [InlineData("--address=localhost:1234", "--dev-host=file")]
    [InlineData("--dev-host=file", "--address=localhost:1234")]
    [InlineData("--dev-host=", "--daylight")]
    [InlineData("--dev-host=file", "--dev-host=other")]
    [InlineData("--dev-host-action=list", "--daylight")]
    public void RejectAmbiguousSelection(string first, string second) =>
        Assert.Throws<ArgumentException>(() => DesktopApp.ParseTarget([first, second]));

    // Bare --dev-host attaches to the latest published target; with another
    // flag following it stays latest, so the former ambiguity case is valid.
    [Fact]
    public void BareDevHostSelectsTheLatestPublishedTarget()
    {
        var target = DesktopApp.ParseTarget(["--dev-host"]);
        Assert.Null(target.Host);
        Assert.False(target.Observe);
        Assert.True(target.Latest);
        var themed = DesktopApp.ParseTarget(["--dev-host", "--daylight"]);
        Assert.True(themed.Latest);
    }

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

    private sealed class TemporarySelection : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("desktop-host-").FullName;
        public string PathName => Path.Combine(Root, "selection.json");
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    [DisposableHostFact]
    public async Task LivePinnedHistoryAfterTransportLoss()
    {
        Assert.Equal("1", Environment.GetEnvironmentVariable("CERCANO_DISABLE_CREDENTIALS"));
        var path = Environment.GetEnvironmentVariable("CERCANO_TEST_DISPOSABLE_SELECTION")!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        // Reject invalid credentials and contract *before* accepting a new launch.
        // Only the supplied disposable host is used. Never edit its selection or token.
        if (!OperatingSystem.IsWindows())
        {
            var copy = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(path, token))!;
            copy.AsObject().Remove("LaunchOperation");
            using var temp = new TemporarySelection();
            var original = copy["TokenFile"]!.GetValue<string>();
            var dummy = Path.Combine(temp.Root, "dummy");
            await File.WriteAllTextAsync(dummy, new string('0', 64), token);
            File.SetUnixFileMode(dummy, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            copy["TokenFile"] = dummy;
            await File.WriteAllTextAsync(temp.PathName, copy.ToJsonString(), token);
            var refused = await Assert.ThrowsAsync<Grpc.Core.RpcException>(() => AgentSession.AttachPinnedAsync(temp.PathName, token));
            Assert.Contains(refused.StatusCode, new[] { Grpc.Core.StatusCode.Unauthenticated, Grpc.Core.StatusCode.PermissionDenied });
            copy["TokenFile"] = original;
            var identity = copy["Identity"]!.AsObject();
            identity[identity.Single(pair => pair.Key.Equals("contract", StringComparison.OrdinalIgnoreCase)).Key] = "incompatible-test-contract";
            await File.WriteAllTextAsync(temp.PathName, copy.ToJsonString(), token);
            var mismatch = await Assert.ThrowsAsync<InvalidOperationException>(() => AgentSession.AttachPinnedAsync(temp.PathName, token));
            Assert.Contains("mismatch", mismatch.Message);
        }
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
