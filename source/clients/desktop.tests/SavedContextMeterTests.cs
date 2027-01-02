using Grpc.Core;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

// Footer context meter for saved chats this window does not own: a read-only
// GetContextUsage query, fenced against chat/session switches and late replies.
public sealed class SavedContextMeterTests
{
    private static readonly DateTimeOffset Utc = new(2026, 12, 31, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task UnownedSavedChatReadsRecordedUsageWithoutTakingControl()
    {
        using var session = new MeterSession();
        session.Usage["b"] = Snapshot(27800, 128000);
        var workspace = await LoadAsync(session);

        workspace.Selected = workspace.Chats.Single(chat => chat.Id == "b");
        await WaitAsync(() => workspace.ContextUsed.Length != 0);

        Assert.Equal(new[] { "b" }, session.Conversations);
        Assert.Equal("27.8k", workspace.ContextUsed);
        Assert.Equal("/ 128k", workspace.ContextMax);
        Assert.Equal("▰▰▱▱▱▱▱▱", workspace.ContextMeter);
        Assert.StartsWith("Saved reading · recorded ", workspace.ContextToolTip);
        Assert.Contains("Saved reading", workspace.ContextSummary);
        // Only the read-only usage query ran: no resume, acquisition or turn.
        Assert.Equal(0, session.OtherCalls);
    }

    [Fact]
    public void SavedAndStaleReadingsAreDistinguishedWithTime()
    {
        var saved = WorkspaceViewModel.DescribeContext(Snapshot(64000, 128000), now: Utc);
        Assert.Equal("▰▰▰▰▱▱▱▱", saved.Meter);
        Assert.Equal("Saved reading · recorded 2023-11-14 22:13", saved.ToolTip);

        var stale = WorkspaceViewModel.DescribeContext(Snapshot(64000, 128000, stale: true), now: Utc);
        Assert.Equal("▰▰▰▰▱▱▱▱", stale.Meter);
        Assert.StartsWith("Saved reading · stale", stale.ToolTip);
        Assert.EndsWith("recorded 2023-11-14 22:13", stale.ToolTip);

        var untimed = WorkspaceViewModel.DescribeContext(Snapshot(1000, 128000, stale: true, computedAt: 0), now: Utc);
        Assert.DoesNotContain("recorded", untimed.ToolTip);
        Assert.Contains("stale", untimed.ToolTip);
    }

    [Fact]
    public void HistoryOnlyEstimateIsLabeledApproximateCountNotPercentage()
    {
        // Host semantics (persistence.GetContextUsage): a history-only
        // measurement is source "none" with raw_tokens and a model_max.
        var host = WorkspaceViewModel.DescribeContext(new Wire.GetContextUsageResponse
        {
            UsageSource = "none", RawTokens = 412000, ModelMax = 128000, ContextWindowKnown = true
        }, now: Utc);
        Assert.Equal("", host.Meter);
        Assert.Equal("~412k", host.Used);
        Assert.Equal("tokens (approx.)", host.Max);
        Assert.DoesNotContain("%", host.Used + host.Max + host.ToolTip);
        Assert.StartsWith("Approximate", host.ToolTip);

        var named = WorkspaceViewModel.DescribeContext(new Wire.GetContextUsageResponse
        {
            UsageSource = "raw_estimate", TokensUsed = 9000, ModelMax = 128000, ContextWindowKnown = true,
            UsageComputedAt = 1_700_000_000
        }, now: Utc);
        Assert.Equal("", named.Meter);
        Assert.Equal("~9k", named.Used);
        Assert.EndsWith("recorded 2023-11-14 22:13", named.ToolTip);
    }

    [Fact]
    public void UnknownWindowShowsCountOnlyAndNoMeasurementShowsNothing()
    {
        var unknown = WorkspaceViewModel.DescribeContext(Snapshot(27800, 128000, known: false), now: Utc);
        Assert.Equal("", unknown.Meter);
        Assert.Equal("27.8k", unknown.Used);
        Assert.Equal("tokens", unknown.Max);
        Assert.Contains("window unknown", unknown.ToolTip);

        var noMax = WorkspaceViewModel.DescribeContext(Snapshot(27800, 0), now: Utc);
        Assert.Equal("", noMax.Meter);
        Assert.Equal("27.8k", noMax.Used);

        // Nothing measured: never a fabricated zero.
        Assert.Equal(WorkspaceViewModel.FooterContext.None, WorkspaceViewModel.DescribeContext(
            new Wire.GetContextUsageResponse { UsageSource = "none", ModelMax = 128000, ContextWindowKnown = true }));
        Assert.Equal(WorkspaceViewModel.FooterContext.None, WorkspaceViewModel.DescribeContext(
            new Wire.GetContextUsageResponse { ModelMax = 128000 }));
        Assert.Equal(WorkspaceViewModel.FooterContext.None, WorkspaceViewModel.DescribeContext(
            new Wire.GetContextUsageResponse { UsageSource = "future-kind", TokensUsed = 5, ModelMax = 10 }));
    }

    [Fact]
    public void LiveAndOwnedReadingsKeepTheLiveFooter()
    {
        var live = WorkspaceViewModel.DescribeContext(new Wire.GetContextUsageResponse
        {
            UsageSource = "live", TokensUsed = 27800, EstimatedRequestTokens = 27800, ModelMax = 128000,
            UsageComputedAt = 1_700_000_000
        }, now: Utc);
        Assert.Equal(("▰▰▱▱▱▱▱▱", "27.8k", "/ 128k", ""), (live.Meter, live.Used, live.Max, live.ToolTip));

        var owned = WorkspaceViewModel.DescribeContext(Snapshot(27800, 128000, known: false), owned: true, now: Utc);
        Assert.Equal(("▰▰▱▱▱▱▱▱", "27.8k", "/ 128k", ""), (owned.Meter, owned.Used, owned.Max, owned.ToolTip));

        // A legacy agent without provenance fields renders as before.
        var legacy = WorkspaceViewModel.DescribeContext(new Wire.GetContextUsageResponse { TokensUsed = 27800, ModelMax = 128000 });
        Assert.Equal(("▰▰▱▱▱▱▱▱", "27.8k", "/ 128k"), (legacy.Meter, legacy.Used, legacy.Max));
    }

    [Fact]
    public async Task RapidSwitchesNeverShowAnotherChatsLateReading()
    {
        using var session = new MeterSession();
        var pending = new Dictionary<string, TaskCompletionSource<Wire.GetContextUsageResponse>>();
        var tokens = new Dictionary<string, CancellationToken>();
        session.Read = (id, token) =>
        {
            var source = new TaskCompletionSource<Wire.GetContextUsageResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            pending[id] = source; tokens[id] = token;
            return source.Task;
        };
        var workspace = await LoadAsync(session);
        var a = workspace.Chats.Single(chat => chat.Id == "a");
        var b = workspace.Chats.Single(chat => chat.Id == "b");
        var c = workspace.Chats.Single(chat => chat.Id == "c");

        workspace.Selected = a;
        pending["a"].SetResult(Snapshot(10000, 100000));
        await WaitAsync(() => workspace.ContextUsed == "10k");

        workspace.Selected = b;
        Assert.False(workspace.HasContextMeter); // old chat's value is cleared immediately
        var firstB = pending["b"];
        var firstBToken = tokens["b"];
        workspace.Selected = c;
        Assert.True(firstBToken.IsCancellationRequested);
        var firstC = pending["c"];

        // Round trip back to b before anything answers: a fresh read is issued.
        workspace.Selected = b;
        Assert.True(tokens["c"].IsCancellationRequested);
        Assert.NotSame(firstB, pending["b"]);

        // Late replies for the abandoned b read and for c must not render.
        firstB.SetResult(Snapshot(90000, 100000));
        firstC.SetResult(Snapshot(50000, 100000));
        await Task.Delay(50);
        Assert.False(workspace.HasContextMeter);

        pending["b"].SetResult(Snapshot(20000, 100000));
        await WaitAsync(() => workspace.ContextUsed == "20k");
        Assert.Equal(new[] { "a", "b", "c", "b" }, session.Conversations);
    }

    [Theory]
    [InlineData(StatusCode.NotFound)]
    [InlineData(StatusCode.PermissionDenied)]
    [InlineData(StatusCode.Unavailable)]
    public async Task FailedReadShowsNothingRatherThanThePreviousChat(StatusCode status)
    {
        using var session = new MeterSession();
        session.Usage["a"] = Snapshot(10000, 100000);
        session.Read = (id, _) => id == "a" ? Task.FromResult(session.Usage["a"])
            : Task.FromException<Wire.GetContextUsageResponse>(new RpcException(new(status, "detail")));
        var workspace = await LoadAsync(session);

        workspace.Selected = workspace.Chats.Single(chat => chat.Id == "a");
        await WaitAsync(() => workspace.ContextUsed == "10k");
        workspace.Selected = workspace.Chats.Single(chat => chat.Id == "b");
        await WaitAsync(() => session.Conversations.Contains("b"));
        await Task.Delay(20);

        Assert.False(workspace.HasContextMeter);
        Assert.Equal("", workspace.ContextSummary);
        Assert.DoesNotContain("detail", workspace.Status ?? "");
    }

    [Fact]
    public async Task SameChatRefreshKeepsTheReadingUntilReplaced()
    {
        using var session = new MeterSession();
        session.Usage["a"] = Snapshot(10000, 100000);
        var workspace = await LoadAsync(session);
        var a = workspace.Chats.Single(chat => chat.Id == "a");
        workspace.Selected = a;
        await WaitAsync(() => workspace.ContextUsed == "10k");

        var next = new TaskCompletionSource<Wire.GetContextUsageResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Read = (_, _) => next.Task;
        workspace.Selected = a; // no-op selection: nothing cleared
        Assert.Equal("10k", workspace.ContextUsed);
        Assert.Single(session.Conversations);
    }

    [Fact]
    public async Task ViewerModeNeverReadsUsage()
    {
        using var session = new MeterSession();
        session.Usage["a"] = Snapshot(10000, 100000);
        var workspace = new WorkspaceViewModel();
        await workspace.WatchAsync(new EmptyViewer(), default);
        await workspace.LoadAsync(session, "fixture", default);
        workspace.Selected = workspace.Chats.Single(chat => chat.Id == "a");
        await Task.Delay(50);

        Assert.Empty(session.Conversations);
        Assert.False(workspace.HasContextMeter);
    }

    internal static Wire.GetContextUsageResponse Snapshot(int used, int max, bool known = true, bool stale = false,
        long computedAt = 1_700_000_000) => new()
    {
        UsageSource = "snapshot", TokensUsed = used, EstimatedRequestTokens = used, ModelMax = max,
        ContextWindowKnown = known, UsageStale = stale, UsageComputedAt = computedAt
    };

    private static async Task<WorkspaceViewModel> LoadAsync(IAgentSession session)
    {
        var workspace = new WorkspaceViewModel();
        await workspace.LoadAsync(session, "fixture", default);
        return workspace;
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition(), "condition not reached");
    }

    private sealed class EmptyViewer : IReplyViewer
    {
        public IAsyncEnumerable<Wire.StreamProcessResponse> Replies(CancellationToken token) => AsyncEnumerable.Empty<Wire.StreamProcessResponse>();
        public Task<Wire.GetConversationTurnsResponse> Snapshot(CancellationToken token) => throw new NotSupportedException();
    }

    internal sealed class MeterSession : IAgentSession, IUsageSession
    {
        internal readonly List<string> Conversations = [];
        internal readonly Dictionary<string, Wire.GetContextUsageResponse> Usage = [];
        internal Func<string, CancellationToken, Task<Wire.GetContextUsageResponse>>? Read;
        internal int OtherCalls;

        public Task<Wire.GetContextUsageResponse> ReadContextUsageAsync(string id, CancellationToken token)
        {
            Conversations.Add(id);
            return Read?.Invoke(id, token) ?? (Usage.TryGetValue(id, out var usage)
                ? Task.FromResult(usage)
                : Task.FromException<Wire.GetContextUsageResponse>(new RpcException(new(StatusCode.NotFound, "missing"))));
        }
        public Task<Wire.GetTokenMetricsResponse> ReadTokenMetricsAsync(string preset, CancellationToken token)
        {
            OtherCalls++;
            throw new NotSupportedException();
        }
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ChatSummary>>([new("a", "First", "", ""), new("b", "Second", "", ""), new("c", "Third", "", "")]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => AsyncEnumerable.Empty<HistoryPage>();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token)
        {
            OtherCalls++;
            throw new NotSupportedException();
        }
        public void Dispose() { }
    }
}
