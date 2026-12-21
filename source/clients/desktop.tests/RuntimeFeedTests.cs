using Xunit;

namespace Cercano.Desktop.Tests;

[Collection("Credential environment")]
public sealed class RuntimeFeedTests
{
    [Fact]
    public async Task WorkspaceShowsLiveRuntimeStatusWithoutSendingWrites()
    {
        using var environment = new AgentSessionTests.CredentialEnvironment("1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        await using var agent = await LoopbackAgent.StartAsync(token, credentialsDisabled: true, runtimeFeed: true);
        using var session = await AgentSession.AttachAsync(agent.Address, token);
        var vm = new WorkspaceViewModel();

        await vm.LoadAsync(session, agent.Address, token).WaitAsync(token);
        while (vm.RuntimeLabel != "mistralrs · ready")
            await Task.Delay(TimeSpan.FromMilliseconds(20), token);

        Assert.Empty(Assert.Single(agent.RuntimeStatusRequests).Runtime);
        // Check the full journal, so even an unsupported write would fail the test.
        string[] expected =
        [
            LoopbackAgent.PolicyPath, LoopbackAgent.ListPath,
            LoopbackAgent.GetOpenRuntimeStatusPath, LoopbackAgent.SubscribeEventsPath
        ];
        Assert.Equal(expected.Order(StringComparer.Ordinal), agent.Calls.ToArray().Order(StringComparer.Ordinal));
        timeout.Cancel();
    }
}
