using System.Collections.Concurrent;
using System.Diagnostics;
using Grpc.Core;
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

        AssertReadOnlyCalls(agent, attempts: 1);
        timeout.Cancel();
    }

    [Fact]
    public async Task WorkspaceRetriesUnavailableRuntimeFeedWithFreshSnapshotAndLiveStatus()
    {
        const string secondSnapshotLabel = "llama_server · not ready";
        const string liveLabel = "mistralrs · ready";
        using var environment = new AgentSessionTests.CredentialEnvironment("1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        await using var agent = await LoopbackAgent.StartAsync(token, credentialsDisabled: true, runtimeFeed: true,
            firstSubscribeStatus: StatusCode.Unavailable);
        using var session = await AgentSession.AttachAsync(agent.Address, token);
        var vm = new WorkspaceViewModel();
        var labels = new ConcurrentQueue<string>();
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(WorkspaceViewModel.RuntimeLabel))
                labels.Enqueue(vm.RuntimeLabel);
        };

        await vm.LoadAsync(session, agent.Address, token).WaitAsync(token);
        await WaitForLabelAsync(() => labels.Contains(liveLabel), token);
        var calls = agent.Calls.ToArray();
        var observed = (Snapshots: calls.Count(path => path == LoopbackAgent.GetOpenRuntimeStatusPath),
            Subscriptions: calls.Count(path => path == LoopbackAgent.SubscribeEventsPath), Label: vm.RuntimeLabel);
        timeout.Cancel();

        Assert.Equal((2, 2, liveLabel), observed);
        Assert.Contains(secondSnapshotLabel, labels.TakeWhile(label => label != liveLabel));
        AssertReadOnlyCalls(agent, attempts: 2);
    }

    [Fact]
    public async Task WorkspaceDoesNotRetryPermissionDeniedRuntimeFeed()
    {
        const string unavailableLabel = "Runtime updates unavailable";
        using var environment = new AgentSessionTests.CredentialEnvironment("1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        await using var agent = await LoopbackAgent.StartAsync(token, credentialsDisabled: true, runtimeFeed: true,
            firstSubscribeStatus: StatusCode.PermissionDenied);
        using var session = await AgentSession.AttachAsync(agent.Address, token);
        var vm = new WorkspaceViewModel();

        await vm.LoadAsync(session, agent.Address, token).WaitAsync(token);
        await WaitForLabelAsync(() => vm.RuntimeLabel == unavailableLabel, token);
        Assert.Equal(unavailableLabel, vm.RuntimeLabel);
        // Keep the workspace alive long enough for a delayed retry to reach the journal.
        await Task.Delay(TimeSpan.FromSeconds(2), token);
        timeout.Cancel();

        Assert.Equal(unavailableLabel, vm.RuntimeLabel);
        AssertReadOnlyCalls(agent, attempts: 1);
    }

    private static async Task WaitForLabelAsync(Func<bool> seen, CancellationToken token)
    {
        var elapsed = Stopwatch.StartNew();
        while (!seen() && elapsed.Elapsed < TimeSpan.FromSeconds(5))
            await Task.Delay(TimeSpan.FromMilliseconds(20), token);
    }

    private static void AssertReadOnlyCalls(LoopbackAgent agent, int attempts)
    {
        Assert.Equal(attempts, agent.RuntimeStatusRequests.Count);
        Assert.All(agent.RuntimeStatusRequests, request => Assert.Empty(request.Runtime));
        // Check the full journal, so even an unsupported write would fail the test.
        // The footer's model chips add read-only GetCloudProviders calls (their
        // count varies with load/selection), so they are filtered before the
        // exact multiplicity check on every other call kind.
        string[] expected =
        [
            LoopbackAgent.PolicyPath, LoopbackAgent.ListPath,
            .. Enumerable.Repeat(LoopbackAgent.GetOpenRuntimeStatusPath, attempts),
            .. Enumerable.Repeat(LoopbackAgent.SubscribeEventsPath, attempts)
        ];
        // The workspace also reads the project snapshot once (read-only); this
        // loopback agent predates projects, so UNIMPLEMENTED stops further reads.
        const string projectSnapshot = "/agent.Agent/GetProjectSnapshot";
        Assert.InRange(agent.Calls.Count(call => call == projectSnapshot), 0, 1);
        var journal = agent.Calls.Where(call => call != LoopbackAgent.GetCloudProvidersPath && call != projectSnapshot);
        Assert.Equal(expected.Order(StringComparer.Ordinal), journal.Order(StringComparer.Ordinal));
    }
}
