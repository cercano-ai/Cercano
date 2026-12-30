using System.Text.Json;
using Grpc.Core;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

[Collection("Credential environment")]
public sealed class McpSessionTests
{
    [Fact]
    public Task CreateSendsExactRequestOnce() =>
        AssertCreateAsync(StatusCode.OK, McpOutcome.Created);

    [Fact]
    public Task CreateAlreadyExistsReturnsDuplicate() =>
        AssertCreateAsync(StatusCode.AlreadyExists, McpOutcome.Duplicate);

    [Fact]
    public Task CreateUnimplementedReturnsUnsupportedWithoutLegacyFallback() =>
        AssertCreateAsync(StatusCode.Unimplemented, McpOutcome.Unsupported);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangeWithoutRegistrationIdReturnsUnsupportedWithoutRpc(bool restart)
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token, mcp: new());
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);
        var entry = new McpEntry("fixture-server", "running", 2);
        var action = restart ? McpAction.Restart : McpAction.Remove;

        Assert.Equal(McpOutcome.Unsupported, await session.ChangeServerAsync(entry, action, timeout.Token));

        Assert.Empty(agent.Calls);
    }

    [Theory]
    [InlineData(false, StatusCode.OK, McpOutcome.Changed)]
    [InlineData(true, StatusCode.OK, McpOutcome.Changed)]
    [InlineData(false, StatusCode.Unimplemented, McpOutcome.Unsupported)]
    [InlineData(true, StatusCode.Unimplemented, McpOutcome.Unsupported)]
    [InlineData(false, StatusCode.Internal, McpOutcome.Unknown)]
    [InlineData(true, StatusCode.Internal, McpOutcome.Unknown)]
    public async Task ChangeSendsExactRegistrationRequestOnceWithoutLegacyFallback(
        bool restart, StatusCode status, McpOutcome expected)
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token, mcp: new(ChangeStatus: status));
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);
        var entry = new McpEntry("fixture-server", "running", 2, "fixture-registration-id");
        var action = restart ? McpAction.Restart : McpAction.Remove;
        var path = restart ? LoopbackAgent.RestartMcpRegistrationPath : LoopbackAgent.RemoveMcpRegistrationPath;
        var sent = new Wire.McpRegistrationRequest { Name = entry.Name, RegistrationId = entry.RegistrationId! };

        Assert.Equal(expected, await session.ChangeServerAsync(entry, action, timeout.Token));

        Assert.Equal(sent, Assert.Single(agent.ChangeMcpRequests));
        // Even on UNIMPLEMENTED, neither of the available legacy RPCs may be called.
        Assert.Equal(path, Assert.Single(agent.Calls));
    }

    [Theory]
    [InlineData(true, StatusCode.OK, McpOutcome.Changed)]
    [InlineData(false, StatusCode.OK, McpOutcome.Changed)]
    [InlineData(true, StatusCode.Unimplemented, McpOutcome.Unsupported)]
    [InlineData(false, StatusCode.FailedPrecondition, McpOutcome.Unknown)]
    public async Task EnabledChangeSendsExactRegistrationOnce(bool enable, StatusCode status, McpOutcome expected)
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token, mcp: new(ChangeStatus: status));
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);

        Assert.Equal(expected, await session.ChangeServerAsync(new("fixture-server", "ready", 2, "fixture-id", !enable),
            enable ? McpAction.Enable : McpAction.Disable, timeout.Token));

        Assert.Equal(new() { Name = "fixture-server", RegistrationId = "fixture-id", Enabled = enable },
            Assert.Single(agent.SetMcpEnabledRequests));
        Assert.Equal(LoopbackAgent.SetMcpEnabledPath, Assert.Single(agent.Calls));
    }

    [Fact]
    public async Task ListReportsSavedEnabledStateAndKnownTransportOnly()
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var reply = new Wire.ListMcpServersResponse
        {
            Servers =
            {
                new Wire.McpServerInfo { Name = "off", State = "disabled", Enabled = false, Transport = "stdio" },
                new Wire.McpServerInfo { Name = "on", State = "ready", Enabled = true, Transport = "https://user:secret@host" },
                new Wire.McpServerInfo { Name = "older", State = "ready" }
            }
        };
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token, mcp: new(ListReply: reply));
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);

        Assert.Equal([new("off", "disabled", 0, "", false, "stdio"), new("on", "ready", 0, "", true), new("older", "ready", 0)],
            await session.ListServersAsync(timeout.Token));
    }

    [Fact]
    public async Task ListReturnsSummaryWithoutLaunchConfigurationOrErrorDetails()
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        const string command = "/fixture/private-command";
        const string arg = "fixture-private-arg";
        const string envKey = "FIXTURE_PRIVATE_ENV";
        const string envValue = "fixture-private-env-value";
        const string error = "fixture-private-error";
        var reply = new Wire.ListMcpServersResponse
        {
            Servers =
            {
                new Wire.McpServerInfo
                {
                    Name = "fixture-server", State = "failed", ToolCount = 2, Error = error,
                    Command = command, Args = { arg }, Env = { { envKey, envValue } }
                }
            }
        };
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token, mcp: new(ListReply: reply));
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);
        IMcpSession mcp = session;

        var entries = await mcp.ListServersAsync(timeout.Token);

        Assert.Equal(new McpEntry("fixture-server", "failed", 2), Assert.Single(entries));
        var serialized = JsonSerializer.Serialize(entries);
        foreach (var marker in new[] { command, arg, envKey, envValue, error })
            Assert.DoesNotContain(marker, serialized, StringComparison.Ordinal);
        Assert.Equal(LoopbackAgent.ListMcpPath, Assert.Single(agent.Calls));
    }

    private static async Task AssertCreateAsync(StatusCode status, McpOutcome expected)
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token, mcp: new(status));
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);
        IMcpSession mcp = session;
        var request = new Wire.AddMcpServerRequest
        {
            Name = "fixture-server",
            Command = "/fixture/server",
            Args = { "--label", "two words", "" },
            Env = { { "FIXTURE_MODE", "test" }, { "FIXTURE_VALUE", "dummy-value" } }
        };
        var sent = request.Clone();

        Assert.Equal(expected, await mcp.CreateServerAsync(request, timeout.Token));

        Assert.Equal(sent, Assert.Single(agent.CreateMcpRequests));
        // The only RPC must be CreateMcpServer, even when the legacy AddMcpServer is available.
        Assert.Equal(LoopbackAgent.CreateMcpPath, Assert.Single(agent.Calls));
    }
}
