using Cercano.Desktop;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

public sealed class RuntimeConfigTests
{
    [Fact]
    public async Task AppliesOnlyOpenRuntimeAfterReadinessAndVerifiesByReadingBack()
    {
        var session = new Fixture("ollama");

        Assert.True(await RuntimeConfig.ApplyAsync(session, "ollama", "llama_server", default));
        Assert.Equal(new Wire.UpdateConfigRequest { OpenRuntime = "llama_server" }, Assert.Single(session.Writes));
        Assert.Equal(new[] { "probe:llama_server", "write", "read" }, session.Calls);
    }

    [Fact]
    public async Task SuccessfulWriteWithStaleReadBackDoesNotVerify()
    {
        var session = new Fixture("ollama") { PersistUpdate = false };

        Assert.False(await RuntimeConfig.ApplyAsync(session, "ollama", "llama_server", default));
        Assert.Equal(new Wire.UpdateConfigRequest { OpenRuntime = "llama_server" }, Assert.Single(session.Writes));
        Assert.Equal(new[] { "probe:llama_server", "write", "read" }, session.Calls);
    }

    [Theory]
    [InlineData(true, "llama_server")]
    [InlineData(false, "unknown")]
    public async Task PinnedSessionOrUnknownTargetIsRefused(bool pinned, string target)
    {
        var session = new Fixture("ollama") { IsPinned = pinned };

        Assert.False(await RuntimeConfig.ApplyAsync(session, "ollama", target, default));
        Assert.Empty(session.Calls);
    }

    [Theory]
    [InlineData("llama_server")]
    [InlineData("mistralrs")]
    public async Task FailedReadinessLeavesRuntimeUnchanged(string target)
    {
        var session = new Fixture("ollama") { Ready = false };

        Assert.False(await RuntimeConfig.ApplyAsync(session, "ollama", target, default));
        Assert.Empty(session.Writes);
        Assert.Equal("ollama", session.Config.OpenRuntime);
        Assert.Equal($"probe:{target}", Assert.Single(session.Calls));
    }

    [Fact]
    public async Task OllamaSwitchDoesNotProbe()
    {
        var session = new Fixture("llama_server") { Ready = false };

        Assert.True(await RuntimeConfig.ApplyAsync(session, "llama_server", "ollama", default));
        Assert.Equal(new Wire.UpdateConfigRequest { OpenRuntime = "ollama" }, Assert.Single(session.Writes));
        Assert.Equal(new[] { "write", "read" }, session.Calls);
    }

    private sealed class Fixture(string runtime) : IGeneralConfigSession, IRuntimeProbe
    {
        public bool IsPinned { get; init; }
        internal bool Ready { get; init; } = true;
        internal bool PersistUpdate { get; init; } = true;
        internal List<Wire.UpdateConfigRequest> Writes { get; } = [];
        internal List<string> Calls { get; } = [];
        internal Wire.GetConfigResponse Config { get; } = new() { OpenRuntime = runtime, WatchdogMode = "strict" };

        public Task<Wire.GetConfigResponse> ReadGeneralConfigAsync(CancellationToken token)
        {
            Calls.Add("read");
            return Task.FromResult(Config.Clone());
        }

        public Task<Wire.UpdateConfigResponse> UpdateGeneralConfigAsync(Wire.UpdateConfigRequest patch, CancellationToken token)
        {
            Writes.Add(patch.Clone());
            Calls.Add("write");
            if (PersistUpdate) Config.OpenRuntime = patch.OpenRuntime;
            return Task.FromResult(new Wire.UpdateConfigResponse { Success = true });
        }

        public Task<bool> ReadyAsync(string runtime, CancellationToken token)
        {
            Calls.Add($"probe:{runtime}");
            return Task.FromResult(Ready);
        }
    }
}
