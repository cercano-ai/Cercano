using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

[Collection("Credential environment")]
public sealed class RuntimeControlSessionTests : IAsyncLifetime
{
    private const string StartPath = "/agent.Agent/StartRuntimeModel";
    private const string StopPath = "/agent.Agent/StopRuntimeModel";
    private const string RestartPath = "/agent.Agent/RestartRuntime";
    private const string CatalogPath = "/agent.Agent/RefreshOnlineCatalog";
    private const string EstimatePath = "/agent.Agent/GetModelRAMEstimate";
    private const string StatusPath = "/agent.Agent/GetRuntimeStatus";

    private sealed class Script
    {
        public Wire.StartRuntimeModelResponse? StartReply;
        public Wire.StopRuntimeModelResponse? StopReply;
        public Wire.RestartRuntimeResponse? RestartReply;
        public Wire.RefreshOnlineCatalogResponse? CatalogReply;
        public Wire.GetModelRAMEstimateResponse? EstimateReply;
        public StatusCode StartStatus = StatusCode.OK;
        public bool StartHang;
    }

    private readonly AgentSessionTests.CredentialEnvironment environment = new(null);
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
    private readonly string root = Directory.CreateTempSubdirectory("runtime-control-fixture-").FullName;
    private readonly Script script = new();
    private readonly ConcurrentQueue<string> paths = new();
    private readonly ConcurrentQueue<Wire.StartRuntimeModelRequest> starts = new();
    private readonly ConcurrentQueue<Wire.StopRuntimeModelRequest> stops = new();
    private readonly ConcurrentQueue<Wire.RestartRuntimeRequest> restarts = new();
    private readonly ConcurrentQueue<Wire.RefreshOnlineCatalogRequest> catalogs = new();
    private readonly ConcurrentQueue<Wire.GetModelRAMEstimateRequest> estimates = new();
    private readonly ConcurrentQueue<Wire.GetRuntimeStatusRequest> statuses = new();
    private readonly ConcurrentQueue<string> startTimeouts = new();
    private readonly ConcurrentQueue<string> stopTimeouts = new();
    private readonly ConcurrentQueue<string> restartTimeouts = new();
    private readonly ConcurrentQueue<string> catalogTimeouts = new();
    private readonly ConcurrentQueue<string> estimateTimeouts = new();
    private readonly ConcurrentQueue<string> statusTimeouts = new();
    private WebApplication host = null!;
    private string address = "";

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(o => o.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http2));
        host = builder.Build();
        host.Run(HandleAsync);
        await host.StartAsync(timeout.Token);
        address = new Uri(host.Urls.Single()).Authority;
    }

    public async Task DisposeAsync()
    {
        await host.StopAsync(timeout.Token);
        await host.DisposeAsync();
        timeout.Dispose();
        environment.Dispose();
        Directory.Delete(root, true);
    }

    private async Task HandleAsync(HttpContext context)
    {
        var response = context.Response;
        var token = context.RequestAborted;
        response.ContentType = "application/grpc";
        switch (context.Request.Path.Value)
        {
            case "/agent.Agent/GetCredentialPolicy":
                await WriteUnaryAsync(response, new Wire.GetCredentialPolicyResponse { CredentialsDisabled = false }, token);
                return;
            case "/agent.Agent/GetDevelopmentHostIdentity":
                await WriteUnaryAsync(response, new Wire.GetDevelopmentHostIdentityResponse
                { HostInstance = "fixture-host", Build = "fixture-build", Contract = "fixture-contract", SchemaVersion = 1 }, token);
                return;
            case "/agent.Agent/CheckRetainedSession":
                await WriteUnaryAsync(response, new Wire.CheckRetainedSessionResponse { State = Wire.RetainedSessionState.Retained }, token);
                return;
            case "/agent.Agent/AttachConversation":
                response.Headers["cercano-terminal-attached"] = "true";
                await context.Request.Body.CopyToAsync(Stream.Null, token);
                await response.Body.FlushAsync(token);
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                catch (OperationCanceledException) { }
                return;
            case StartPath:
                paths.Enqueue(StartPath);
                startTimeouts.Enqueue(context.Request.Headers["grpc-timeout"].ToString());
                starts.Enqueue(await ReadUnaryAsync(context.Request, Wire.StartRuntimeModelRequest.Parser, token));
                await RunUnaryAsync(response, token, script.StartReply!, script.StartStatus, script.StartHang);
                return;
            case StopPath:
                paths.Enqueue(StopPath);
                stopTimeouts.Enqueue(context.Request.Headers["grpc-timeout"].ToString());
                stops.Enqueue(await ReadUnaryAsync(context.Request, Wire.StopRuntimeModelRequest.Parser, token));
                await WriteUnaryAsync(response, script.StopReply!, token);
                return;
            case RestartPath:
                paths.Enqueue(RestartPath);
                restartTimeouts.Enqueue(context.Request.Headers["grpc-timeout"].ToString());
                restarts.Enqueue(await ReadUnaryAsync(context.Request, Wire.RestartRuntimeRequest.Parser, token));
                await WriteUnaryAsync(response, script.RestartReply!, token);
                return;
            case CatalogPath:
                paths.Enqueue(CatalogPath);
                catalogTimeouts.Enqueue(context.Request.Headers["grpc-timeout"].ToString());
                catalogs.Enqueue(await ReadUnaryAsync(context.Request, Wire.RefreshOnlineCatalogRequest.Parser, token));
                await WriteUnaryAsync(response, script.CatalogReply!, token);
                return;
            case EstimatePath:
                paths.Enqueue(EstimatePath);
                estimateTimeouts.Enqueue(context.Request.Headers["grpc-timeout"].ToString());
                estimates.Enqueue(await ReadUnaryAsync(context.Request, Wire.GetModelRAMEstimateRequest.Parser, token));
                await WriteUnaryAsync(response, script.EstimateReply!, token);
                return;
            case StatusPath:
                paths.Enqueue(StatusPath);
                statusTimeouts.Enqueue(context.Request.Headers["grpc-timeout"].ToString());
                statuses.Enqueue(await ReadUnaryAsync(context.Request, Wire.GetRuntimeStatusRequest.Parser, token));
                await WriteUnaryAsync(response, new Wire.GetRuntimeStatusResponse(), token);
                return;
            default:
                response.Headers["grpc-status"] = "12";
                return;
        }
    }

    private async Task RunUnaryAsync(HttpResponse response, CancellationToken token, IMessage reply,
        StatusCode status, bool hang)
    {
        if (hang)
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) { }
            return;
        }
        if (status != StatusCode.OK)
        {
            response.Headers["grpc-status"] = ((int)status).ToString();
            return;
        }
        await WriteUnaryAsync(response, reply, token);
    }

    [Fact]
    public async Task StartSendsTheRuntimeAndModelIdWithTheDashboardDeadline()
    {
        script.StartReply = new Wire.StartRuntimeModelResponse
        {
            Ok = true,
            Instance = new Wire.RuntimeInstance { Id = "inst-1", Runtime = "llama_server", ModelId = "m", State = "running" }
        };
        using var session = await AttachAsync(timeout.Token, observe: false);

        var instance = await session.StartModelAsync("llama_server", "model-a", timeout.Token);

        Assert.Equal("inst-1", instance.Id);
        Assert.Equal(new Wire.StartRuntimeModelRequest { Runtime = "llama_server", ModelId = "model-a" }, Assert.Single(starts));
        Assert.Equal([StartPath], paths);
        AssertSingleTimeout(startTimeouts, minimumMilliseconds: 89_000);
        Assert.Empty(stops);
        Assert.Empty(restarts);
        Assert.Empty(catalogs);
        Assert.Empty(estimates);
        Assert.Empty(statuses);
    }

    [Fact]
    public async Task AStartRefusalSurfacesOneFixedMessageWithoutServerText()
    {
        script.StartReply = new Wire.StartRuntimeModelResponse { Ok = false, Error = "secret-server-detail" };
        using var session = await AttachAsync(timeout.Token, observe: false);

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.StartModelAsync("llama_server", "model-a", timeout.Token));

        Assert.Equal(AgentSession.StartFailure, refusal.Message);
        Assert.DoesNotContain("secret", refusal.Message);
        Assert.Single(starts);
        Assert.Equal([StartPath], paths);
    }

    [Fact]
    public async Task FailedStartRpcsAreNotRetried()
    {
        script.StartStatus = StatusCode.Unavailable;
        using var session = await AttachAsync(timeout.Token, observe: false);

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.StartModelAsync("llama_server", "model-a", timeout.Token));

        Assert.Equal(AgentSession.StartFailure, refusal.Message);
        Assert.DoesNotContain("unavailable", refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Single(starts);
        // A fresh start after the failure proves the failed call was not
        // silently retried inside the first one; each start is one wire call.
        script.StartStatus = StatusCode.OK;
        script.StartReply = new Wire.StartRuntimeModelResponse { Ok = true, Instance = new Wire.RuntimeInstance { Id = "i" } };
        await session.StartModelAsync("llama_server", "model-a", timeout.Token);
        Assert.Equal(2, starts.Count);
        Assert.Equal(2, paths.Count);
    }

    [Fact]
    public async Task StopSendsTheInstanceIdWithTheDashboardDeadline()
    {
        script.StopReply = new Wire.StopRuntimeModelResponse { Ok = true };
        using var session = await AttachAsync(timeout.Token, observe: false);

        Assert.True(await session.StopModelAsync("inst-9", timeout.Token));

        Assert.Equal(new Wire.StopRuntimeModelRequest { InstanceId = "inst-9" }, Assert.Single(stops));
        Assert.Equal([StopPath], paths);
        AssertSingleTimeout(stopTimeouts, minimumMilliseconds: 14_000);
        Assert.Empty(starts);
        Assert.Empty(restarts);
        Assert.Empty(catalogs);
        Assert.Empty(estimates);
        Assert.Empty(statuses);
    }

    [Fact]
    public async Task AStopRefusalSurfacesOneFixedMessage()
    {
        script.StopReply = new Wire.StopRuntimeModelResponse { Ok = false, Error = "secret-server-detail" };
        using var session = await AttachAsync(timeout.Token, observe: false);

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.StopModelAsync("inst-9", timeout.Token));

        Assert.Equal(AgentSession.StopFailure, refusal.Message);
        Assert.DoesNotContain("secret", refusal.Message);
        Assert.Single(stops);
    }

    [Fact]
    public async Task RestartSendsAllThreeIdsOnTheRestartRuntimeRoute()
    {
        script.RestartReply = new Wire.RestartRuntimeResponse
        {
            Ok = true,
            Instance = new Wire.RuntimeInstance { Id = "inst-2", Runtime = "llama_server", ModelId = "model-b", State = "running" }
        };
        using var session = await AttachAsync(timeout.Token, observe: false);

        var instance = await session.RestartModelAsync("inst-2", "llama_server", "model-b", timeout.Token);

        Assert.Equal("inst-2", instance.Id);
        Assert.Equal(new Wire.RestartRuntimeRequest { InstanceId = "inst-2", Runtime = "llama_server", ModelId = "model-b" },
            Assert.Single(restarts));
        Assert.Equal([RestartPath], paths);
        AssertSingleTimeout(restartTimeouts, minimumMilliseconds: 89_000);
        Assert.Empty(starts);
        Assert.Empty(stops);
        Assert.Empty(catalogs);
        Assert.Empty(estimates);
        Assert.Empty(statuses);
    }

    [Fact]
    public async Task ARestartRefusalSurfacesOneFixedMessage()
    {
        script.RestartReply = new Wire.RestartRuntimeResponse { Ok = false, Error = "secret-server-detail" };
        using var session = await AttachAsync(timeout.Token, observe: false);

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.RestartModelAsync("inst-2", "llama_server", "model-b", timeout.Token));

        Assert.Equal(AgentSession.RestartFailure, refusal.Message);
        Assert.DoesNotContain("secret", refusal.Message);
        Assert.Single(restarts);
    }

    [Fact]
    public async Task CatalogRefreshSendsAnEmptyRequestWithTheDashboardDeadline()
    {
        script.CatalogReply = new Wire.RefreshOnlineCatalogResponse { CatalogUpdatedAt = "2026-01-01T00:00:00Z", ModelCount = 3 };
        using var session = await AttachAsync(timeout.Token, observe: false);

        Assert.True(await session.RefreshCatalogAsync(timeout.Token));

        Assert.Equal(new Wire.RefreshOnlineCatalogRequest(), Assert.Single(catalogs));
        Assert.Equal([CatalogPath], paths);
        AssertSingleTimeout(catalogTimeouts, minimumMilliseconds: 29_000);
        Assert.Empty(starts);
        Assert.Empty(stops);
        Assert.Empty(restarts);
        Assert.Empty(estimates);
        Assert.Empty(statuses);
    }

    [Fact]
    public async Task ACatalogRefreshRefusalSurfacesOneFixedMessage()
    {
        script.CatalogReply = new Wire.RefreshOnlineCatalogResponse { Error = "secret-server-detail" };
        using var session = await AttachAsync(timeout.Token, observe: false);

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.RefreshCatalogAsync(timeout.Token));

        Assert.Equal(AgentSession.CatalogFailure, refusal.Message);
        Assert.DoesNotContain("secret", refusal.Message);
        Assert.Single(catalogs);
    }

    [Fact]
    public async Task DownloadedModelsEstimateRamFromTheInventoryEntry()
    {
        script.EstimateReply = new Wire.GetModelRAMEstimateResponse
        { WeightsBytes = 4_000_000_000, KvBytesPerToken = 200_000, MaxContextTokens = 32_768, SystemRamBytes = 32_000_000_000 };
        using var session = await AttachAsync(timeout.Token, observe: false);

        var estimate = await session.EstimateRamAsync(
            new Wire.RuntimeModel { Runtime = "llama_server", Id = "model-a", DownloadState = "downloaded" }, timeout.Token);

        Assert.Equal(4_000_000_000, estimate.WeightsBytes);
        Assert.Equal(new Wire.GetModelRAMEstimateRequest { Runtime = "llama_server", ModelId = "model-a" }, Assert.Single(estimates));
        Assert.Equal([EstimatePath], paths);
        AssertSingleTimeout(estimateTimeouts, minimumMilliseconds: 19_000);
        Assert.Empty(starts);
        Assert.Empty(stops);
        Assert.Empty(restarts);
        Assert.Empty(catalogs);
        Assert.Empty(statuses);
    }

    [Fact]
    public async Task CatalogModelsEstimateRamFromTheCatalogReference()
    {
        script.EstimateReply = new Wire.GetModelRAMEstimateResponse { WeightsBytes = 1_000, Architecture = "llama" };
        using var session = await AttachAsync(timeout.Token, observe: false);

        await session.EstimateRamAsync(
            new Wire.RuntimeModel { CatalogId = "llama3:8b", CatalogSource = "ollama", DownloadState = "not_downloaded" }, timeout.Token);

        Assert.Equal(new Wire.GetModelRAMEstimateRequest { CatalogId = "llama3:8b", CatalogSource = "ollama" }, Assert.Single(estimates));
        Assert.Single(paths);
    }

    [Fact]
    public async Task AMissingRuntimeAndCatalogRefIsRefusedWithoutAnRpc()
    {
        using var session = await AttachAsync(timeout.Token, observe: false);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            session.EstimateRamAsync(new Wire.RuntimeModel { DisplayName = "loose" }, timeout.Token));
        Assert.Empty(estimates);
        Assert.Empty(paths);
    }

    [Fact]
    public async Task TheStatusSnapshotUsesTheDashboardDeadline()
    {
        using var session = await AttachAsync(timeout.Token, observe: false);

        var status = await session.RuntimeStatusAsync(timeout.Token);

        Assert.Equal(new Wire.GetRuntimeStatusResponse(), status);
        Assert.Equal(new Wire.GetRuntimeStatusRequest(), Assert.Single(statuses));
        Assert.Equal([StatusPath], paths);
        AssertSingleTimeout(statusTimeouts, minimumMilliseconds: 2_000);
        Assert.Empty(starts);
        Assert.Empty(stops);
        Assert.Empty(restarts);
        Assert.Empty(catalogs);
        Assert.Empty(estimates);
    }

    [Fact]
    public async Task ViewerRefusesBeforeAnyRpc()
    {
        using var viewer = await AttachAsync(timeout.Token, observe: true);

        var startRefusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            viewer.StartModelAsync("llama_server", "model-a", timeout.Token));
        var stopRefusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            viewer.StopModelAsync("inst-9", timeout.Token));
        var restartRefusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            viewer.RestartModelAsync("inst-9", "llama_server", "model-a", timeout.Token));
        var catalogRefusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            viewer.RefreshCatalogAsync(timeout.Token));
        var estimateRefusal = await Assert.ThrowsAnyAsync<Exception>(() =>
            viewer.EstimateRamAsync(new Wire.RuntimeModel { Runtime = "llama_server", Id = "a", DownloadState = "downloaded" }, timeout.Token));
        var statusRefusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            viewer.RuntimeStatusAsync(timeout.Token));

        Assert.Equal("Read-only viewer.", startRefusal.Message);
        Assert.Equal("Read-only viewer.", stopRefusal.Message);
        Assert.Equal("Read-only viewer.", restartRefusal.Message);
        Assert.Equal("Read-only viewer.", catalogRefusal.Message);
        Assert.Equal("Read-only viewer.", estimateRefusal.Message);
        Assert.Equal("Read-only viewer.", statusRefusal.Message);
        Assert.Empty(starts);
        Assert.Empty(stops);
        Assert.Empty(restarts);
        Assert.Empty(catalogs);
        Assert.Empty(estimates);
        Assert.Empty(statuses);
        Assert.Empty(paths);
    }

    [Theory]
    [InlineData("", "model-a")]
    [InlineData(" ", "model-a")]
    [InlineData("llama_server", "")]
    [InlineData("llama_server", " ")]
    public async Task BlankStartIdsAreRefusedWithoutAnRpc(string runtime, string modelId)
    {
        using var session = await AttachAsync(timeout.Token, observe: false);

        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            session.StartModelAsync(runtime, modelId, timeout.Token));
        Assert.Empty(starts);
        Assert.Empty(paths);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task BlankStopInstanceIdsAreRefusedWithoutAnRpc(string instanceId)
    {
        using var session = await AttachAsync(timeout.Token, observe: false);

        await Assert.ThrowsAnyAsync<ArgumentException>(() => session.StopModelAsync(instanceId, timeout.Token));
        Assert.Empty(stops);
        Assert.Empty(paths);
    }

    [Theory]
    [InlineData("", "llama_server", "model-a")]
    [InlineData("inst-9", "", "model-a")]
    [InlineData("inst-9", "llama_server", " ")]
    public async Task BlankRestartIdsAreRefusedWithoutAnRpc(string instanceId, string runtime, string modelId)
    {
        using var session = await AttachAsync(timeout.Token, observe: false);

        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            session.RestartModelAsync(instanceId, runtime, modelId, timeout.Token));
        Assert.Empty(restarts);
        Assert.Empty(paths);
    }

    [Fact]
    public async Task PendingStartStopsOnCallerCancellationWithoutRetry()
    {
        script.StartHang = true;
        using var caller = new CancellationTokenSource();
        using var session = await AttachAsync(timeout.Token, observe: false);

        var pending = session.StartModelAsync("llama_server", "model-a", caller.Token);
        while (starts.IsEmpty) await Task.Delay(50, timeout.Token);
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

        Assert.Single(starts);
        Assert.Equal([StartPath], paths);
        AssertSingleTimeout(startTimeouts, minimumMilliseconds: 89_000);
    }

    private async Task<AgentSession> AttachAsync(CancellationToken token, bool observe)
    {
        var tokenFile = Path.Combine(root, "token");
        var pinFile = Path.Combine(root, "pin.json");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var writer = new StreamWriter(tokenFile, options))
            await writer.WriteAsync(new string('a', 64));
        await File.WriteAllTextAsync(pinFile, JsonSerializer.Serialize(new
        {
            Endpoint = address, TokenFile = tokenFile, Conversation = "fixture-runtime", Epoch = "fixture-epoch",
            Identity = new { Host = "fixture-host", Build = "fixture-build", Contract = "fixture-contract", Schema = 1, Store = "fixture-store" }
        }), token);
        return await AgentSession.AttachPinnedAsync(pinFile, token, observe);
    }

    private static void AssertSingleTimeout(ConcurrentQueue<string> timeouts, long minimumMilliseconds)
    {
        var value = Assert.Single(timeouts);
        Assert.NotEmpty(value);
        var scale = value[^1] switch { 'S' => 1000, 'm' => 1, 'M' => 60_000, _ => throw new FormatException() };
        var milliseconds = scale * long.Parse(value.AsSpan(0, value.Length - 1), CultureInfo.InvariantCulture);
        Assert.InRange(milliseconds, minimumMilliseconds, minimumMilliseconds + 1000);
    }

    private static async Task WriteMessageAsync(HttpResponse response, IMessage message, CancellationToken token)
    {
        var payload = message.ToByteArray();
        var header = new byte[5]; // Uncompressed flag followed by big-endian message length.
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), payload.Length);
        await response.Body.WriteAsync(header, token);
        await response.Body.WriteAsync(payload, token);
    }

    private static async Task WriteUnaryAsync(HttpResponse response, IMessage message, CancellationToken token)
    {
        await WriteMessageAsync(response, message, token);
        response.AppendTrailer("grpc-status", "0");
    }

    private static async Task<T> ReadUnaryAsync<T>(HttpRequest request, MessageParser<T> parser,
        CancellationToken token) where T : IMessage<T>
    {
        var header = new byte[5];
        await request.Body.ReadExactlyAsync(header, token);
        var length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1));
        if (header[0] != 0 || length is < 0 or > 64 * 1024)
            throw new InvalidDataException("Expected a small, uncompressed gRPC request.");

        var payload = new byte[length];
        await request.Body.ReadExactlyAsync(payload, token);
        if (await request.Body.ReadAsync(header.AsMemory(0, 1), token) != 0)
            throw new InvalidDataException("Expected exactly one gRPC request message.");
        return parser.ParseFrom(payload);
    }
}
