using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Grpc.Core;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

[Collection("Credential environment")]
public sealed class ContextEditSessionTests
{
    private const string Rationale = "fixture rationale";

    [Fact]
    public async Task ProposeSendsOneRequestAndReturnsConfirmedDeletions()
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token, contextEdit: new(
            Propose: new() { DeleteIds = { "t1", "t2" }, Rationale = Rationale }));
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);

        var response = await session.ProposeAsync("fixture-chat", "  prune stale turns  ", timeout.Token);

        Assert.Equal(new[] { "t1", "t2" }, response.DeleteIds);
        Assert.Equal(Rationale, response.Rationale);
        Assert.Equal(new Wire.ProposeContextEditRequest { ConversationId = "fixture-chat", Instruction = "prune stale turns" },
            Assert.Single(agent.ProposeRequests));
        AssertSingleTimeout(agent.ProposeTimeouts, minimumMilliseconds: 29_000);
        Assert.Equal([LoopbackAgent.ProposePath], agent.Calls);
    }

    [Fact]
    public async Task RemoveTurnsSendsOneRequestAndReturnsDeletedCount()
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token,
            contextEdit: new(Delete: new() { Deleted = 2 }));
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);

        Assert.Equal(2, await session.RemoveTurnsAsync("fixture-chat", ["t1", "t2"], timeout.Token));

        Assert.Equal(new Wire.DeleteConversationTurnsRequest { ConversationId = "fixture-chat", TurnId = { "t1", "t2" } },
            Assert.Single(agent.DeleteTurnsRequests));
        AssertSingleTimeout(agent.DeleteTurnsTimeouts, minimumMilliseconds: 9_000);
        Assert.Equal([LoopbackAgent.DeleteTurnsPath], agent.Calls);
    }

    [Fact]
    public async Task EmptyTurnListIsANoOpWithoutAnRpc()
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token);
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);

        Assert.Equal(0, await session.RemoveTurnsAsync("fixture-chat", [], timeout.Token));
        Assert.Empty(agent.Calls);
        Assert.Empty(agent.DeleteTurnsRequests);
    }

    [Theory]
    [InlineData("", "instruction")]
    [InlineData(" \t\n", "instruction")]
    [InlineData("fixture-chat", "")]
    [InlineData("fixture-chat", " \t\n")]
    public async Task InvalidProposeArgumentsAreRefusedWithoutAnRpc(string chat, string instruction)
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token);
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);

        await Assert.ThrowsAnyAsync<ArgumentException>(
            () => session.ProposeAsync(chat, instruction, timeout.Token));
        Assert.Empty(agent.Calls);
        Assert.Empty(agent.ProposeRequests);
    }

    [Fact]
    public async Task InvalidOrDuplicateTurnIdsAreRefusedWithoutAnRpc()
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token);
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);

        await Assert.ThrowsAnyAsync<ArgumentException>(() => session.RemoveTurnsAsync("fixture-chat", ["t1", " "], timeout.Token));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => session.RemoveTurnsAsync("fixture-chat", ["t1", "t1"], timeout.Token));
        Assert.Empty(agent.Calls);
        Assert.Empty(agent.DeleteTurnsRequests);
    }

    [Theory]
    [InlineData(StatusCode.Unavailable, StatusCode.OK)]
    [InlineData(StatusCode.DeadlineExceeded, StatusCode.OK)]
    [InlineData(StatusCode.OK, StatusCode.PermissionDenied)]
    public async Task FailedCallsAreNotRetried(StatusCode proposeStatus, StatusCode deleteStatus)
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token, contextEdit: new(
            Propose: new() { DeleteIds = { "t1" }, Rationale = Rationale }, Delete: new() { Deleted = 1 },
            ProposeStatus: proposeStatus, DeleteStatus: deleteStatus));
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);

        if (proposeStatus != StatusCode.OK)
            await Assert.ThrowsAnyAsync<RpcException>(() => session.ProposeAsync("fixture-chat", "prune", timeout.Token));
        else
            await Assert.ThrowsAnyAsync<RpcException>(() => session.RemoveTurnsAsync("fixture-chat", ["t1"], timeout.Token));

        // Exactly one attempt for the failing call and none for the other.
        Assert.Equal(proposeStatus != StatusCode.OK ? 1 : 0, agent.ProposeRequests.Count);
        Assert.Equal(proposeStatus == StatusCode.OK ? 1 : 0, agent.DeleteTurnsRequests.Count);
    }

    [Fact]
    public async Task PendingProposeStopsOnCallerCancellationWithoutRetry()
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var caller = new CancellationTokenSource();
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token, contextEdit: new(Hang: true));
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);

        var pending = session.ProposeAsync("fixture-chat", "prune", caller.Token);
        while (agent.ProposeRequests.IsEmpty) await Task.Delay(50, timeout.Token);
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

        Assert.Single(agent.ProposeRequests);
        Assert.Equal([LoopbackAgent.ProposePath], agent.Calls);
    }

    [Fact]
    public async Task ViewerAndWrongPinnedConversationRefuseWithoutContextEditCalls()
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var identity = new Wire.GetDevelopmentHostIdentityResponse
        {
            HostInstance = "fixture-host", Build = "fixture-build", Contract = "fixture-contract", SchemaVersion = 1
        };
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token,
            viewer: new(identity), contextEdit: new(Propose: new() { DeleteIds = { "t1" }, Rationale = Rationale }));

        var root = Directory.CreateTempSubdirectory("context-edit-fixture-");
        try
        {
            using (var viewer = await AttachAsync(agent, "fixture-chat", timeout.Token, observe: true, root))
            {
                var attached = agent.Calls.ToArray();
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    viewer.ProposeAsync("fixture-chat", "prune", timeout.Token));
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    viewer.RemoveTurnsAsync("fixture-chat", ["t1"], timeout.Token));
                Assert.Equal(attached, agent.Calls.ToArray());
                Assert.Empty(agent.ProposeRequests);
                Assert.Empty(agent.DeleteTurnsRequests);
            }

            using (var owner = await AttachAsync(agent, "other-chat", timeout.Token, observe: false, root))
            {
                var attached = agent.Calls.Where(path =>
                    path != LoopbackAgent.IdentityPath && path != LoopbackAgent.RetainedPath &&
                    path != LoopbackAgent.OwnerAttach).ToArray();
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    owner.ProposeAsync("fixture-chat", "prune", timeout.Token));
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    owner.RemoveTurnsAsync("fixture-chat", ["t1"], timeout.Token));
                Assert.Equal(attached, agent.Calls.Where(path =>
                    path != LoopbackAgent.IdentityPath && path != LoopbackAgent.RetainedPath &&
                    path != LoopbackAgent.OwnerAttach).ToArray());
                Assert.Empty(agent.ProposeRequests);
                Assert.Empty(agent.DeleteTurnsRequests);
            }
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task<AgentSession> AttachAsync(LoopbackAgent agent, string conversation,
        CancellationToken token, bool observe, DirectoryInfo root)
    {
        var identity = new Wire.GetDevelopmentHostIdentityResponse
        {
            HostInstance = "fixture-host", Build = "fixture-build", Contract = "fixture-contract", SchemaVersion = 1
        };
        var tokenFile = Path.Combine(root.FullName, $"token-{conversation}");
        var pinFile = Path.Combine(root.FullName, $"selection-{conversation}.json");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var writer = new StreamWriter(tokenFile, options))
            await writer.WriteAsync(new string('a', 64));
        await File.WriteAllTextAsync(pinFile, JsonSerializer.Serialize(new
        {
            Endpoint = agent.Address, TokenFile = tokenFile, Conversation = conversation, Epoch = "fixture-epoch",
            Identity = new { Host = identity.HostInstance, identity.Build, identity.Contract, Schema = identity.SchemaVersion, Store = "fixture-store" }
        }), token);
        return await AgentSession.AttachPinnedAsync(pinFile, token, observe);
    }

    private static void AssertSingleTimeout(ConcurrentQueue<string> timeouts, long minimumMilliseconds)
    {
        var value = Assert.Single(timeouts);
        var scale = value[^1] switch { 'S' => 1000, 'm' => 1, _ => throw new FormatException() };
        var milliseconds = scale * long.Parse(value.AsSpan(0, value.Length - 1), CultureInfo.InvariantCulture);
        Assert.InRange(milliseconds, minimumMilliseconds, minimumMilliseconds + 1000);
    }
}
