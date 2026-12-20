using Google.Protobuf;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

[CollectionDefinition("Credential environment", DisableParallelization = true)]
public sealed class CredentialEnvironmentCollection { }

[Collection("Credential environment")]
public sealed class AgentSessionTests
{
    private const string Profile = "fixture-profile";
    private const string DummyKey = "dummy-key-not-a-credential";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExactDecisionHasExplicitChoice(bool allow)
    {
        using var environment = new CredentialEnvironment(null);
        using var timeout = CreateTimeout();
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token);
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);
        foreach (var length in new[] { 0, 31, 33 })
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.DecideAsync(
                "chat", "tool", "prompt", allow, ByteString.CopyFrom(new byte[length]), timeout.Token));
        var proof = ByteString.CopyFrom(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        Assert.True(await session.DecideAsync("chat", "tool", "prompt", allow, proof, timeout.Token));
        var request = Assert.Single(agent.Decisions);
        Assert.Equal(proof, request.DecisionProof);
        Assert.True(request.HasAllow);
        Assert.Equal(("chat", "tool", "prompt", allow),
            (request.ConversationId, request.ToolUseId, request.InputRequestId, request.Allow));
        Assert.Equal("/agent.Agent/DecideToolPrompt", Assert.Single(agent.Calls));
    }

    [Fact]
    public async Task ListsConversationsAndSendsKeyOnceToTheAttachedEndpoint()
    {
        using var environment = new CredentialEnvironment(null);
        using var timeout = CreateTimeout();
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token);
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);

        var chat = Assert.Single(await session.ListAsync(timeout.Token));
        Assert.Equal(new ChatSummary("fixture-chat", "Loopback chat", "/fixture/project", "Fixture recap"), chat);

        await session.SetCloudProfileKeyAsync(Profile, DummyKey, timeout.Token);

        var request = Assert.Single(agent.KeyRequests);
        Assert.Equal(Profile, request.Name);
        Assert.Equal(DummyKey, request.ApiKey);
        Assert.Equal(1, agent.Calls.Count(path => path == LoopbackAgent.ListPath));
        Assert.Equal(1, agent.Calls.Count(path => path == LoopbackAgent.SetKeyPath));
    }

    [Fact]
    public async Task ReadsRecapFromMatchingConversationOnly()
    {
        using var environment = new CredentialEnvironment(null);
        using var timeout = CreateTimeout();
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token);
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);

        Assert.Equal("Refreshed recap", await session.ReadRecapAsync("fixture-chat", timeout.Token));
        Assert.Null(await session.ReadRecapAsync("another-chat", timeout.Token));
        Assert.Equal(["fixture-chat", "another-chat"], agent.ConversationReads);
        Assert.All(agent.Calls, path => Assert.Equal(LoopbackAgent.GetConversationPath, path));
    }

    [Fact]
    public async Task UnsuccessfulKeyResponseThrowsWithoutLeakingKeyOrAgentError()
    {
        using var environment = new CredentialEnvironment(null);
        using var timeout = CreateTimeout();
        const string agentErrorMarker = "fixture-internal-error-detail";
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token, keyReply: new Wire.SetCloudProfileKeyResponse
        {
            Ok = false,
            Error = $"{agentErrorMarker}: rejected {DummyKey}"
        });
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => session.SetCloudProfileKeyAsync(Profile, DummyKey, timeout.Token));

        Assert.DoesNotContain(DummyKey, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(agentErrorMarker, error.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, agent.Calls.Count(path => path == LoopbackAgent.SetKeyPath));
        Assert.Equal(DummyKey, Assert.Single(agent.KeyRequests).ApiKey);
    }

    [Theory]
    [InlineData("")]
    [InlineData("127.0.0.1")]
    [InlineData("127.0.0.1:not-a-port")]
    [InlineData("127.0.0.1:65536")]
    public async Task MalformedAddressIsRejected(string address)
    {
        using var environment = new CredentialEnvironment(null);
        using var timeout = CreateTimeout();

        await Assert.ThrowsAnyAsync<ArgumentException>(async () =>
        {
            using var session = await AgentSession.AttachAsync(address, timeout.Token);
        });
    }

    [Theory]
    [InlineData(false)] // Explicitly credential-enabled.
    [InlineData(null)]  // No attestation RPC on an older agent.
    public async Task CredentialIsolationRejectsAttachWithoutPositiveAttestation(bool? credentialsDisabled)
    {
        using var environment = new CredentialEnvironment("1");
        using var timeout = CreateTimeout();
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token, credentialsDisabled);

        var failure = await Record.ExceptionAsync(async () =>
        {
            using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);
        });

        Assert.NotNull(failure);
        Assert.False(timeout.IsCancellationRequested);
        var calls = agent.Calls.ToArray();
        Assert.NotEmpty(calls);
        Assert.All(calls, path => Assert.Equal(LoopbackAgent.PolicyPath, path));
        Assert.Empty(agent.KeyRequests);
    }

    [Fact]
    public async Task AttestedCredentialIsolationAllowsListButRejectsKeyWithoutSendingIt()
    {
        using var environment = new CredentialEnvironment("1");
        using var timeout = CreateTimeout();
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token, credentialsDisabled: true);
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);
        Assert.Equal(LoopbackAgent.PolicyPath, agent.Calls.ToArray().FirstOrDefault());

        Assert.Single(await session.ListAsync(timeout.Token));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => session.SetCloudProfileKeyAsync(Profile, DummyKey, timeout.Token));

        Assert.Contains(LoopbackAgent.ListPath, agent.Calls);
        Assert.DoesNotContain(LoopbackAgent.SetKeyPath, agent.Calls);
        Assert.Empty(agent.KeyRequests);
    }

    [Fact]
    public async Task DevelopmentLauncherRequiresPinnedHost()
    {
        using var environment = new CredentialEnvironment(null);
        Environment.SetEnvironmentVariable("CERCANO_LAUNCHED_DEVELOPMENT", "1");
        await Assert.ThrowsAsync<InvalidOperationException>(() => AgentSession.AttachAsync("localhost:12345", default));
    }

    private static CancellationTokenSource CreateTimeout() => new(TimeSpan.FromSeconds(10));

    internal sealed class CredentialEnvironment : IDisposable
    {
        private const string Name = "CERCANO_DISABLE_CREDENTIALS";
        private readonly string? previous = Environment.GetEnvironmentVariable(Name);

        private const string Launcher = "CERCANO_LAUNCHED_DEVELOPMENT";
        private readonly string? launcher = Environment.GetEnvironmentVariable(Launcher);

        internal CredentialEnvironment(string? value)
        {
            Environment.SetEnvironmentVariable(Launcher, null);
            Environment.SetEnvironmentVariable(Name, value);
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable(Name, previous);
            Environment.SetEnvironmentVariable(Launcher, launcher);
        }
    }
}
