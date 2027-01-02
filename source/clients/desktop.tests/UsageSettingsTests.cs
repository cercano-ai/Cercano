using System.Text.Json;
using Grpc.Core;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

[Collection("Credential environment")]
public sealed class UsageSettingsTests
{
    [Fact]
    public async Task ReadsRequestedPeriodAndSelectedConversation()
    {
        using var session = new UsageSession();
        var workspace = await LoadAsync(session);
        workspace.Selected = workspace.Chats.Single(chat => chat.Id == "b");
        var metrics = new List<UsageReading>();
        var context = new List<UsageReading>();
        // The footer meter also reads the selected chat; count only this page's read.
        var before = session.Conversations.Count;

        await new UsageRefresh(workspace, false, metrics.Add).RefreshAsync("30d", default);
        await new UsageRefresh(workspace, true, context.Add).RefreshAsync("7d", default);

        Assert.Equal("30d", Assert.Single(session.Periods));
        Assert.Equal("b", Assert.Single(session.Conversations.Skip(before)));
        Assert.Same(session.Metrics, metrics[^1].Metrics);
        Assert.Same(session.Context, context[^1].Context);
        Assert.Equal("Second chat", context[^1].ChatTitle);
    }

    [Fact]
    public async Task DisconnectedUnselectedAndViewerScopesDoNotRead()
    {
        var workspace = new WorkspaceViewModel();
        var readings = new List<UsageReading>();
        var context = new UsageRefresh(workspace, true, readings.Add);
        await context.RefreshAsync("7d", default);
        Assert.Contains("Connect", readings[^1].Message);

        using var session = new UsageSession();
        workspace = await LoadAsync(session);
        await new UsageRefresh(workspace, true, readings.Add).RefreshAsync("7d", default);
        Assert.Contains("Select a conversation", readings[^1].Message);
        Assert.Empty(session.Conversations);

        workspace = new();
        await workspace.WatchAsync(new EmptyViewer(), default);
        // Even if an agent and selection exist, the viewer flag must take precedence.
        await workspace.LoadAsync(session, "fixture", default);
        workspace.Selected = workspace.Chats.Single(chat => chat.Id == "a");
        foreach (var isContext in new[] { true, false })
        {
            await new UsageRefresh(workspace, isContext, readings.Add).RefreshAsync("7d", default);
            Assert.Contains("viewer mode", readings[^1].Message);
        }
        Assert.Empty(session.Conversations);
        Assert.Empty(session.Periods);
    }

    [Fact]
    public async Task OlderPeriodCannotPublishEvenWhenItsAgentIgnoresCancellation()
    {
        using var session = new UsageSession();
        var workspace = await LoadAsync(session);
        var stale = new TaskCompletionSource<Wire.GetTokenMetricsResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken firstToken = default;
        session.ReadMetrics = (period, token) =>
        {
            if (period != "today") return Task.FromResult(session.Metrics);
            firstToken = token;
            return stale.Task;
        };
        var readings = new List<UsageReading>();
        var refresh = new UsageRefresh(workspace, false, readings.Add);

        var first = refresh.RefreshAsync("today", default);
        await refresh.RefreshAsync("all", default);
        Assert.True(firstToken.IsCancellationRequested);
        stale.SetResult(new());
        await first;

        Assert.Equal(new[] { "today", "all" }, session.Periods);
        Assert.Same(session.Metrics, Assert.Single(readings, reading => reading.Metrics != null).Metrics);
        Assert.Same(session.Metrics, readings[^1].Metrics);
    }

    [Fact]
    public async Task SelectionRoundTripCannotReviveOldContext()
    {
        using var session = new UsageSession();
        var workspace = await LoadAsync(session);
        var firstChat = workspace.Chats.Single(chat => chat.Id == "a");
        workspace.Selected = firstChat;
        var stale = new TaskCompletionSource<Wire.GetContextUsageResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken? observed = null;
        // The first read after this point is the page's; later ones are the footer meter's.
        session.ReadContext = (_, token) => { observed ??= token; return stale.Task; };
        var readings = new List<UsageReading>();
        var refresh = new UsageRefresh(workspace, true, readings.Add);
        var before = session.Conversations.Count;

        var first = refresh.RefreshAsync("7d", default);
        Assert.Equal("a", Assert.Single(session.Conversations.Skip(before)));
        workspace.Selected = workspace.Chats.Single(chat => chat.Id == "b");
        workspace.Selected = firstChat;
        Assert.True(observed!.Value.IsCancellationRequested);
        stale.SetResult(session.Context);
        await first;

        Assert.All(readings, reading => Assert.Null(reading.Context));
        Assert.Contains("Refresh", readings[^1].Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellingShellOrWorkspaceLifetimeDiscardsTheReading(bool cancelLifetime)
    {
        using var session = new UsageSession();
        using var lifetime = new CancellationTokenSource();
        using var shell = new CancellationTokenSource();
        var workspace = await LoadAsync(session, lifetime.Token);
        var stale = new TaskCompletionSource<Wire.GetTokenMetricsResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken observed = default;
        session.ReadMetrics = (_, token) => { observed = token; return stale.Task; };
        var readings = new List<UsageReading>();
        var first = new UsageRefresh(workspace, false, readings.Add).RefreshAsync("today", shell.Token);

        (cancelLifetime ? lifetime : shell).Cancel();
        Assert.True(observed.IsCancellationRequested);
        await first;
        stale.SetResult(session.Metrics);

        Assert.All(readings, reading => Assert.Null(reading.Metrics));
        Assert.Contains(cancelLifetime ? "Connect" : "Refresh", readings[^1].Message);
    }

    [Theory]
    [InlineData(StatusCode.Unimplemented, "does not support")]
    [InlineData(StatusCode.PermissionDenied, "denied access")]
    [InlineData(StatusCode.DeadlineExceeded, "timed out")]
    [InlineData(StatusCode.Unavailable, "Could not load usage")]
    public async Task RpcFailuresDoNotExposeAgentDetails(StatusCode status, string expected)
    {
        const string secret = "private-agent-error-detail";
        using var session = new UsageSession
        {
            ReadMetrics = (_, _) => throw new RpcException(new(status, secret), new Metadata { { "diagnostic", secret } })
        };
        var workspace = await LoadAsync(session);
        var readings = new List<UsageReading>();
        await new UsageRefresh(workspace, false, readings.Add).RefreshAsync("7d", default);

        var message = Assert.IsType<string>(readings[^1].Message);
        Assert.Contains(expected, message);
        Assert.DoesNotContain(secret, message);
    }

    [Fact]
    public async Task SessionCallsBothUsageRpcPathsAndNoMutationPaths()
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token);
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);

        // The shared fixture is an older agent without usage handlers.
        await Assert.ThrowsAsync<RpcException>(() => session.ReadTokenMetricsAsync("7d", timeout.Token));
        await Assert.ThrowsAsync<RpcException>(() => session.ReadContextUsageAsync("fixture-chat", timeout.Token));
        Assert.Equal(new[] { "/agent.Agent/GetTokenMetrics", "/agent.Agent/GetContextUsage" }, agent.Calls.ToArray());
    }

    [Fact]
    public async Task PinnedViewerSessionRejectsBothUsageCallsLocally()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        using var environment = new AgentSessionTests.CredentialEnvironment("1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var identity = new Wire.GetDevelopmentHostIdentityResponse
        {
            HostInstance = "fixture-host", Build = "fixture-build", Contract = "fixture-contract", SchemaVersion = 1
        };
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token, credentialsDisabled: true,
            viewer: new LoopbackAgent.ViewerScript(identity));
        var root = Directory.CreateTempSubdirectory("usage-viewer-");
        try
        {
            var tokenFile = Path.Combine(root.FullName, "token");
            var pinFile = Path.Combine(root.FullName, "selection.json");
            await File.WriteAllTextAsync(tokenFile, new string('a', 64), timeout.Token);
            await File.WriteAllTextAsync(pinFile, JsonSerializer.Serialize(new
            {
                Endpoint = agent.Address, TokenFile = tokenFile, Conversation = "fixture-chat", Epoch = "fixture-epoch",
                Identity = new { Host = identity.HostInstance, identity.Build, identity.Contract, Schema = identity.SchemaVersion, Store = "fixture-store" }
            }), timeout.Token);
            File.SetUnixFileMode(tokenFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.SetUnixFileMode(pinFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            using var session = await AgentSession.AttachPinnedAsync(pinFile, timeout.Token, observe: true);
            var calls = agent.Calls.ToArray();

            await Assert.ThrowsAsync<InvalidOperationException>(() => session.ReadTokenMetricsAsync("7d", timeout.Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.ReadContextUsageAsync("fixture-chat", timeout.Token));
            Assert.Equal(calls, agent.Calls.ToArray());
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task<WorkspaceViewModel> LoadAsync(UsageSession session, CancellationToken token = default)
    {
        var workspace = new WorkspaceViewModel();
        await workspace.LoadAsync(session, "fixture", token);
        return workspace;
    }

    private sealed class EmptyViewer : IReplyViewer
    {
        public IAsyncEnumerable<Wire.StreamProcessResponse> Replies(CancellationToken token) => AsyncEnumerable.Empty<Wire.StreamProcessResponse>();
        public Task<Wire.GetConversationTurnsResponse> Snapshot(CancellationToken token) => throw new NotSupportedException();
    }

    private sealed class UsageSession : IAgentSession, IUsageSession
    {
        internal readonly List<string> Periods = [];
        internal readonly List<string> Conversations = [];
        internal readonly Wire.GetTokenMetricsResponse Metrics = new() { Totals = new() { Records = 1 } };
        internal readonly Wire.GetContextUsageResponse Context = new() { UsageSource = "snapshot", UsageStale = true };
        internal Func<string, CancellationToken, Task<Wire.GetTokenMetricsResponse>>? ReadMetrics;
        internal Func<string, CancellationToken, Task<Wire.GetContextUsageResponse>>? ReadContext;

        public Task<Wire.GetTokenMetricsResponse> ReadTokenMetricsAsync(string preset, CancellationToken token)
        {
            Periods.Add(preset);
            return ReadMetrics?.Invoke(preset, token) ?? Task.FromResult(Metrics);
        }
        public Task<Wire.GetContextUsageResponse> ReadContextUsageAsync(string id, CancellationToken token)
        {
            Conversations.Add(id);
            return ReadContext?.Invoke(id, token) ?? Task.FromResult(Context);
        }
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("a", "First chat", "", ""), new("b", "Second chat", "", "")]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => AsyncEnumerable.Empty<HistoryPage>();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
