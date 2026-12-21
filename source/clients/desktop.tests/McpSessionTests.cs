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
