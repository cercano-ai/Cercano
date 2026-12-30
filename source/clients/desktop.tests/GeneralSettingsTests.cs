using Cercano.Desktop;
using Grpc.Core;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

public sealed class GeneralSettingsTests
{
    [Fact]
    public async Task AppliesOnlyChangedFieldsAndAdoptsReadBackIncludingUnrelatedChanges()
    {
        var session = new Fixture();
        var page = await Load(session);
        var before = page.State.Values!;
        await page.ApplyAsync(before);
        Assert.Empty(session.Writes);
        Assert.Equal(1, session.Reads);

        session.Config = Config();
        session.Config.AgentShutdownOnLastClient = false;
        session.Config.WatchdogMode = "strict";
        session.Config.WatchdogEcho = true; // a separate writer changes an unrelated setting
        await page.ApplyAsync(before with { Shutdown = false, Watchdog = before.Watchdog! with { Mode = "strict" } });

        Assert.Equal(new Wire.UpdateConfigRequest { AgentShutdownOnLastClient = "false", WatchdogMode = "strict" }, Assert.Single(session.Writes));
        Assert.Equal(new[] { "read", "write", "read" }, session.Calls);
        Assert.True(page.State.CanWrite);
        Assert.False(page.State.Values!.Shutdown);
        Assert.True(page.State.Values.Watchdog!.Echo);
        Assert.Contains("restart", page.State.Message);
    }

    [Fact]
    public void DetectsSupportWithoutTreatingProtoDefaultsAsSettings()
    {
        Assert.Equal(new GeneralValues(null, null), GeneralValues.Read(new()));
        var config = Config();
        config.AgentShutdownOnLastClient = false;
        Assert.Null(GeneralValues.Read(config).Shutdown);
        Assert.NotNull(GeneralValues.Read(config).Watchdog);
        config.MistralrsPaMemoryMb = "1024";
        Assert.False(GeneralValues.Read(config).Shutdown);
        config.WatchdogMode = "unknown";
        Assert.Null(GeneralValues.Read(config).Watchdog);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("100")]
    [InlineData("1.5")]
    [InlineData("")]
    public async Task InvalidEscalationDoesNotWrite(string text)
    {
        var session = new Fixture();
        var page = await Load(session);
        var baseline = page.State.Values!;
        var draft = baseline with { Watchdog = baseline.Watchdog! with { Escalation = text == "" ? null : decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture) } };
        await page.ApplyAsync(draft);
        Assert.Empty(session.Writes);
        Assert.Contains("1 to 99", page.State.Message);
    }

    [Fact]
    public void EmitsExplicitBooleanFalseAndInvariantEscalationWithoutTouchingChecks()
    {
        var config = Config();
        config.WatchdogEcho = true;
        var original = GeneralValues.Read(config);
        var draft = original with { Watchdog = original.Watchdog! with { Enabled = false, Echo = false, Escalation = 99 } };
        Assert.Equal(new Wire.UpdateConfigRequest { WatchdogEnabled = "false", WatchdogEcho = "false", WatchdogEscalateAfter = "99" }, original.Patch(draft));
    }

    [Theory]
    [InlineData("rejected", 1)]
    [InlineData("denied", 1)]
    [InlineData("unimplemented", 1)]
    [InlineData("write failed", 1)]
    [InlineData("read-back failed", 2)]
    [InlineData("empty read-back", 2)]
    [InlineData("mismatch", 2)]
    public async Task FailedWritesAreSanitizedAndNeverRetried(string failure, int reads)
    {
        var session = new Fixture();
        var page = await Load(session);
        session.Write = _ => failure switch
        {
            "rejected" => Task.FromResult(new Wire.UpdateConfigResponse { Message = "raw agent error" }),
            "denied" => throw Rpc(StatusCode.PermissionDenied),
            "unimplemented" => throw Rpc(StatusCode.Unimplemented),
            "write failed" => throw Rpc(StatusCode.Unavailable),
            _ => Task.FromResult(new Wire.UpdateConfigResponse { Success = true })
        };
        if (failure == "read-back failed") session.Read = _ => throw Rpc(StatusCode.DeadlineExceeded);
        if (failure == "empty read-back") session.Config = new();
        var draft = page.State.Values! with { Shutdown = false };
        await page.ApplyAsync(draft);
        await page.ApplyAsync(draft); // explicit refresh is required even after an uncertain result
        Assert.Single(session.Writes);
        Assert.Equal(reads, session.Reads);
        Assert.False(page.State.CanWrite);
        Assert.NotEmpty(page.State.Message);
        Assert.DoesNotContain("raw agent error", page.State.Message);
        Assert.DoesNotContain("verified.", page.State.Message);
    }

    [Fact]
    public async Task UnsupportedReadNeverEnablesWrites()
    {
        var session = new Fixture { Read = _ => throw Rpc(StatusCode.Unimplemented) };
        var page = await Load(session);
        await page.ApplyAsync(GeneralValues.Read(Config()) with { Shutdown = false });
        Assert.Equal(1, session.Reads);
        Assert.Empty(session.Writes);
        Assert.False(page.State.CanWrite);
        Assert.Contains("does not support", page.State.Message);
    }

    [Fact]
    public async Task PinnedOwnerCanSaveAndViewerCannotEvenRead()
    {
        var pinned = new Fixture { IsPinned = true };
        pinned.Config.EditPermissions = new() { AllFields = true };
        var page = await Load(pinned);
        Assert.True(page.State.CanWrite);
        pinned.Config.WatchdogEcho = true;
        await page.ApplyAsync(page.State.Values! with { Watchdog = page.State.Values.Watchdog! with { Echo = true } });
        Assert.Equal(new Wire.UpdateConfigRequest { WatchdogEcho = "true" }, Assert.Single(pinned.Writes));
        Assert.Equal(2, pinned.Reads);
        Assert.Contains("verified", page.State.Message);

        var workspace = new WorkspaceViewModel();
        await workspace.WatchAsync(new EmptyViewer(), default);
        var available = new Fixture();
        page = await Load(available, workspace);
        await page.ApplyAsync(GeneralValues.Read(Config()) with { Shutdown = false });
        Assert.Empty(available.Calls);
        Assert.Contains("viewer", page.State.Message);
    }

    [Fact]
    public async Task CancelledWriteCannotStartReadBackOrPublishSuccess()
    {
        using var token = new CancellationTokenSource();
        var session = new Fixture();
        var page = await Load(session, token: token.Token);
        var late = new TaskCompletionSource<Wire.UpdateConfigResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Write = _ => late.Task;
        var apply = page.ApplyAsync(page.State.Values! with { Shutdown = false });
        token.Cancel();
        await apply;
        late.SetResult(new() { Success = true });
        Assert.Equal(1, session.Reads);
        Assert.Single(session.Writes);
        Assert.False(page.State.CanWrite);
    }

    [Fact]
    public async Task ReplacedWorkspaceIgnoresStaleReadEvenIfFixtureIgnoresCancellation()
    {
        var workspace = new WorkspaceViewModel();
        var pending = new TaskCompletionSource<Wire.GetConfigResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new Fixture { Read = _ => pending.Task };
        await workspace.LoadAsync(session, "fixture", default);
        var page = new GeneralConfig(workspace, _ => { });
        var read = page.RefreshAsync(default);
        await workspace.LoadAsync(new Fixture(), "replacement", default);
        await read;
        pending.SetResult(Config());
        Assert.Null(page.State.Values);
        Assert.False(page.State.CanWrite);
    }

    [Fact]
    public void DevelopmentSettingsNeedSupportAndEmitOnlyChanges()
    {
        Assert.Null(GeneralValues.Read(Config()).Development);
        var config = Config();
        config.SupportsLlamaSettings = true;
        config.ToolLoopMaxIterations = 40;
        config.WatchdogChecks = "plain-english,future-check,design-decisions";
        var saved = GeneralValues.Read(config);
        var tools = saved.Development!;
        Assert.Equal("design-decisions,plain-english,future-check", tools.Checks);
        Assert.Equal(0, saved.Patch(saved).CalculateSize());
        var patch = saved.Patch(saved with { Development = tools with
        {
            ToolSteps = -1, Compaction = true, RawDays = 0, CompactedDays = 30, KeepForever = true, Checks = ""
        } });
        Assert.Equal(new Wire.UpdateConfigRequest
        {
            ToolLoopMaxIterations = "-1", CompactionEnabled = "true", CompactedRetentionDays = "30", KeepForever = "true", WatchdogChecks = "-"
        }, patch);
        Assert.False(saved.Confirms(patch));
        Assert.False(GeneralValues.Read(new()).Confirms(patch));
        config.ToolLoopMaxIterations = -1;
        config.CompactionEnabled = config.KeepForever = true;
        config.CompactedRetentionDays = 30;
        config.WatchdogChecks = "";
        Assert.True(GeneralValues.Read(config).Confirms(patch));
    }

    [Theory]
    [InlineData(-2.0, 0.0)]
    [InlineData(1.5, 0.0)]
    [InlineData(null, 0.0)]
    [InlineData(1.0, -1.0)]
    [InlineData(1.0, null)]
    public async Task InvalidDevelopmentNumberDoesNotWrite(double? steps, double? days)
    {
        var session = new Fixture();
        session.Config.SupportsLlamaSettings = true;
        session.Config.RawRetentionDays = 7;
        var page = await Load(session);
        var saved = page.State.Values!;
        await page.ApplyAsync(saved with { Development = saved.Development! with { ToolSteps = (decimal?)steps, RawDays = (decimal?)days } });
        Assert.Empty(session.Writes);
        Assert.Contains("whole number", page.State.Message);
    }

    private static Wire.GetConfigResponse Config() => new()
    {
        AgentShutdownOnLastClient = true, WatchdogMode = "challenge-and-justify", WatchdogEnabled = true,
        WatchdogEscalateAfter = "3", WatchdogChecks = "existing,unchanged"
    };

    private static RpcException Rpc(StatusCode code) => new(new Status(code, "raw agent error"));

    private static async Task<GeneralConfig> Load(Fixture session, WorkspaceViewModel? workspace = null, CancellationToken token = default)
    {
        workspace ??= new();
        await workspace.LoadAsync(session, "fixture", default);
        var page = new GeneralConfig(workspace, _ => { });
        await page.RefreshAsync(token);
        return page;
    }

    private sealed class Fixture : IAgentSession, IGeneralConfigSession
    {
        public bool IsPinned { get; init; }
        internal int Reads { get; private set; }
        internal List<Wire.UpdateConfigRequest> Writes { get; } = [];
        internal List<string> Calls { get; } = [];
        internal Wire.GetConfigResponse Config { get; set; } = GeneralSettingsTests.Config();
        internal Func<CancellationToken, Task<Wire.GetConfigResponse>>? Read { get; set; }
        internal Func<CancellationToken, Task<Wire.UpdateConfigResponse>>? Write { get; set; }

        public Task<Wire.GetConfigResponse> ReadGeneralConfigAsync(CancellationToken token)
        {
            Reads++;
            Calls.Add("read");
            return Read?.Invoke(token) ?? Task.FromResult(Config.Clone());
        }
        public Task<Wire.UpdateConfigResponse> UpdateGeneralConfigAsync(Wire.UpdateConfigRequest patch, CancellationToken token)
        {
            Writes.Add(patch.Clone());
            Calls.Add("write");
            return Write?.Invoke(token) ?? Task.FromResult(new Wire.UpdateConfigResponse { Success = true });
        }
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ChatSummary>>([]);
        public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) => AsyncEnumerable.Empty<HistoryPage>();
        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }

    private sealed class EmptyViewer : IReplyViewer
    {
        public IAsyncEnumerable<Wire.StreamProcessResponse> Replies(CancellationToken token) => AsyncEnumerable.Empty<Wire.StreamProcessResponse>();
        public Task<Wire.GetConversationTurnsResponse> Snapshot(CancellationToken token) => throw new NotSupportedException();
    }
}
