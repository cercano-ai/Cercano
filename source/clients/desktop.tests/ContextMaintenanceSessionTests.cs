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
public sealed class ContextMaintenanceSessionTests : IAsyncLifetime
{
    private const string PolicyPath = "/agent.Agent/GetCredentialPolicy";
    private const string IdentityPath = "/agent.Agent/GetDevelopmentHostIdentity";
    private const string RetainedPath = "/agent.Agent/CheckRetainedSession";
    private const string AttachPath = "/agent.Agent/AttachConversation";
    private const string CompactionPath = "/agent.Agent/GetCompactionState";
    private const string ElidePath = "/agent.Agent/ElideContext";
    private const string RegenPath = "/agent.Agent/RegenerateContext";

    private sealed class UnaryScript
    {
        public IMessage? Reply;
        public StatusCode Status = StatusCode.OK;
        public bool Hang;
    }

    private sealed class RegenScript
    {
        public IReadOnlyList<Wire.RegenerateContextProgress> Frames = Array.Empty<Wire.RegenerateContextProgress>();
        public StatusCode Status = StatusCode.OK;
        public bool Hang;
    }

    private readonly AgentSessionTests.CredentialEnvironment environment = new(null);
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
    private readonly string root = Directory.CreateTempSubdirectory("context-maintenance-fixture-").FullName;
    private readonly UnaryScript compaction = new();
    private readonly UnaryScript elide = new();
    private readonly RegenScript regen = new();
    private readonly ConcurrentQueue<IMessage> compactionRequests = new();
    private readonly ConcurrentQueue<IMessage> elideRequests = new();
    private readonly ConcurrentQueue<Wire.RegenerateContextRequest> regenRequests = new();
    private readonly ConcurrentQueue<string> paths = new();
    private readonly ConcurrentQueue<string> compactionTimeouts = new();
    private readonly ConcurrentQueue<string> elideTimeouts = new();
    private readonly ConcurrentQueue<string> regenTimeouts = new();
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
            case PolicyPath:
                await WriteUnaryAsync(response, new Wire.GetCredentialPolicyResponse { CredentialsDisabled = false }, token);
                return;
            case IdentityPath:
                await WriteUnaryAsync(response, new Wire.GetDevelopmentHostIdentityResponse
                { HostInstance = "fixture-host", Build = "fixture-build", Contract = "fixture-contract", SchemaVersion = 1 }, token);
                return;
            case RetainedPath:
                await WriteUnaryAsync(response, new Wire.CheckRetainedSessionResponse { State = Wire.RetainedSessionState.Retained }, token);
                return;
            case AttachPath:
                response.Headers["cercano-terminal-attached"] = "true";
                await context.Request.Body.CopyToAsync(Stream.Null, token);
                await response.Body.FlushAsync(token);
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                catch (OperationCanceledException) { }
                return;
            case CompactionPath:
                paths.Enqueue(CompactionPath);
                compactionTimeouts.Enqueue(context.Request.Headers["grpc-timeout"].ToString());
                compactionRequests.Enqueue(await ReadUnaryAsync(context.Request, Wire.GetCompactionStateRequest.Parser, token));
                await RunUnaryAsync(response, compaction, token);
                return;
            case ElidePath:
                paths.Enqueue(ElidePath);
                elideTimeouts.Enqueue(context.Request.Headers["grpc-timeout"].ToString());
                elideRequests.Enqueue(await ReadUnaryAsync(context.Request, Wire.ElideContextRequest.Parser, token));
                await RunUnaryAsync(response, elide, token);
                return;
            case RegenPath:
                paths.Enqueue(RegenPath);
                regenTimeouts.Enqueue(context.Request.Headers["grpc-timeout"].ToString());
                regenRequests.Enqueue(await ReadUnaryAsync(context.Request, Wire.RegenerateContextRequest.Parser, token));
                if (regen.Hang)
                {
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                    catch (OperationCanceledException) { }
                    return;
                }
                if (regen.Status != StatusCode.OK)
                {
                    response.Headers["grpc-status"] = ((int)regen.Status).ToString();
                    return;
                }
                foreach (var frame in regen.Frames)
                    await WriteMessageAsync(response, frame, token);
                await response.Body.FlushAsync(token);
                response.AppendTrailer("grpc-status", "0");
                return;
            default:
                response.Headers["grpc-status"] = "12";
                return;
        }
    }

    private static async Task RunUnaryAsync(HttpResponse response, UnaryScript script, CancellationToken token)
    {
        if (script.Hang)
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) { }
            return;
        }
        if (script.Status != StatusCode.OK)
        {
            response.Headers["grpc-status"] = ((int)script.Status).ToString();
            return;
        }
        await WriteUnaryAsync(response, script.Reply!, token);
    }

    [Fact]
    public async Task ReadCompactionSendsOneRequestAndMapsTheState()
    {
        compaction.Reply = new Wire.GetCompactionStateResponse
        {
            FrozenThrough = 1234, FrozenTurns = 5, LiveTurns = 9, CompactedSegments = 2,
            RawTokens = 30_000, SentTokens = 12_000, ConsolidatedSummary = "frozen summary", Compacting = true
        };
        using var session = await AgentSession.AttachAsync(address, timeout.Token);

        var state = await session.ReadCompactionAsync("fixture-chat", timeout.Token);

        Assert.Equal(new CompactionState(1234, 5, 9, 2, 30_000, 12_000, "frozen summary", true), state);
        Assert.Equal(new Wire.GetCompactionStateRequest { ConversationId = "fixture-chat" }, Assert.Single(compactionRequests));
        Assert.Equal([CompactionPath], paths);
        AssertSingleTimeout(compactionTimeouts, minimumMilliseconds: 1_000);
    }

    [Fact]
    public async Task ElideSendsOneRequestAndReturnsTheCounts()
    {
        elide.Reply = new Wire.ElideContextResponse { PreTokens = 30_000, PostTokens = 9_000, Stubbed = 14 };
        using var session = await AgentSession.AttachAsync(address, timeout.Token);

        var counts = await session.ElideAsync("fixture-chat", timeout.Token);

        Assert.Equal((30_000, 9_000, 14), counts);
        Assert.Equal(new Wire.ElideContextRequest { ConversationId = "fixture-chat" }, Assert.Single(elideRequests));
        Assert.Equal([ElidePath], paths);
        // The terminal issues ElideContext on context.Background() — no deadline
        // (source/clients/cli/internal/ui/context_regen.go:46); so no grpc-timeout header.
        Assert.Equal("", Assert.Single(elideTimeouts));
    }

    [Theory]
    [InlineData(ContextRebuild.Full, false, false)]
    [InlineData(ContextRebuild.Incremental, true, false)]
    [InlineData(ContextRebuild.ClearOnly, false, true)]
    public async Task RebuildSendsTheExactWireFieldsForEachMode(ContextRebuild mode, bool incremental, bool clearOnly)
    {
        regen.Frames = [new Wire.RegenerateContextProgress { Done = true, Ok = true, Line = "context rebuilt: ~1 → ~1 tokens" }];
        using var session = await AgentSession.AttachAsync(address, timeout.Token);

        var collected = await CollectAsync(session, "fixture-chat", mode);

        Assert.Equal(new Wire.RegenerateContextRequest { ConversationId = "fixture-chat", Incremental = incremental, ClearOnly = clearOnly },
            Assert.Single(regenRequests));
        Assert.Equal([RegenPath], paths);
        Assert.Equal("", Assert.Single(regenTimeouts));
        Assert.Single(collected, p => p.Done && p.Ok);
    }

    [Fact]
    public async Task RebuildHappyPathYieldsFramesInOrderAndEndsAfterDone()
    {
        regen.Frames =
        [
            new Wire.RegenerateContextProgress { Line = "collecting raw turns" },
            new Wire.RegenerateContextProgress { Line = "compacting" },
            new Wire.RegenerateContextProgress { Done = true, Ok = true, Line = "context rebuilt: ~30000 → ~12000 tokens", PreTokens = 30_000, PostTokens = 12_000 }
        ];
        using var session = await AgentSession.AttachAsync(address, timeout.Token);

        var collected = await CollectAsync(session, "fixture-chat", ContextRebuild.Full);

        Assert.Equal(
        [
            new ContextProgress("collecting raw turns", false, false, 0, 0),
            new ContextProgress("compacting", false, false, 0, 0),
            new ContextProgress("context rebuilt: ~30000 → ~12000 tokens", true, true, 30_000, 12_000)
        ], collected);
        Assert.Single(regenRequests);
        Assert.Equal([RegenPath], paths);
    }

    [Fact]
    public async Task RebuildDoneWithOkFalseThrowsWithoutLeakingTheServerError()
    {
        var serverError = "compaction exploded: secret-internal-detail";
        regen.Frames = [new Wire.RegenerateContextProgress { Done = true, Ok = false, Error = serverError, PreTokens = 30_000 }];
        using var session = await AgentSession.AttachAsync(address, timeout.Token);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CollectAsync(session, "fixture-chat", ContextRebuild.Full));

        Assert.Equal("Context rebuild failed.", error.Message);
        Assert.DoesNotContain("secret-internal-detail", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(serverError, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RebuildMidStreamErrorFrameThrowsWithoutLeakingTheServerError()
    {
        regen.Frames =
        [
            new Wire.RegenerateContextProgress { Line = "collecting raw turns" },
            new Wire.RegenerateContextProgress { Error = "store-locked: secret-internal-detail" }
        ];
        using var session = await AgentSession.AttachAsync(address, timeout.Token);

        var collected = new List<ContextProgress>();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var progress in session.RebuildAsync("fixture-chat", ContextRebuild.Full, timeout.Token))
                collected.Add(progress);
        });

        Assert.Equal("Context rebuild failed.", error.Message);
        Assert.DoesNotContain("secret-internal-detail", error.Message, StringComparison.Ordinal);
        Assert.Single(collected, p => p.Line == "collecting raw turns");
    }

    [Fact]
    public async Task RebuildStreamEndingWithoutDoneThrows()
    {
        regen.Frames =
        [
            new Wire.RegenerateContextProgress { Line = "collecting raw turns" },
            new Wire.RegenerateContextProgress { Line = "compacting" }
        ];
        using var session = await AgentSession.AttachAsync(address, timeout.Token);

        var error = await Assert.ThrowsAsync<IOException>(
            () => CollectAsync(session, "fixture-chat", ContextRebuild.Full));

        Assert.Equal("Context rebuild ended early.", error.Message);
    }

    [Fact]
    public async Task RebuildFramesAfterDoneAreAProtocolError()
    {
        regen.Frames =
        [
            new Wire.RegenerateContextProgress { Done = true, Ok = true, Line = "context rebuilt: ~1 → ~1 tokens" },
            new Wire.RegenerateContextProgress { Line = "stray frame" }
        ];
        using var session = await AgentSession.AttachAsync(address, timeout.Token);

        var collected = new List<ContextProgress>();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var progress in session.RebuildAsync("fixture-chat", ContextRebuild.Full, timeout.Token))
                collected.Add(progress);
        });

        Assert.Contains("terminal frame", error.Message, StringComparison.Ordinal);
        Assert.Single(collected, p => p.Done && p.Ok);
    }

    [Theory]
    [InlineData(ContextMaintenanceSessionTests.UnavailableStatus)]
    [InlineData(ContextMaintenanceSessionTests.DeadlineStatus)]
    public async Task ElideFailuresAreNotRetried(StatusCode status)
    {
        elide.Status = status;
        using var session = await AgentSession.AttachAsync(address, timeout.Token);

        await Assert.ThrowsAnyAsync<RpcException>(() => session.ElideAsync("fixture-chat", timeout.Token));

        Assert.Single(elideRequests);
        Assert.Equal([ElidePath], paths);
    }

    [Fact]
    public async Task RebuildFailuresAreNotRetried()
    {
        regen.Status = StatusCode.Unavailable;
        using var session = await AgentSession.AttachAsync(address, timeout.Token);

        await Assert.ThrowsAnyAsync<RpcException>(
            () => CollectAsync(session, "fixture-chat", ContextRebuild.Full));

        Assert.Single(regenRequests);
        Assert.Equal([RegenPath], paths);
    }

    private const StatusCode UnavailableStatus = StatusCode.Unavailable;
    private const StatusCode DeadlineStatus = StatusCode.DeadlineExceeded;

    [Theory]
    [InlineData("")]
    [InlineData(" \t")]
    public async Task InvalidElideArgumentsAreRefusedWithoutAnRpc(string chat)
    {
        using var session = await AgentSession.AttachAsync(address, timeout.Token);

        await Assert.ThrowsAnyAsync<ArgumentException>(() => session.ElideAsync(chat, timeout.Token));

        Assert.Empty(elideRequests);
        Assert.Empty(paths);
    }

    [Fact]
    public async Task ViewerAndWrongPinnedConversationRefuseBeforeAnyRpc()
    {
        using (var viewer = await AttachAsync("fixture-chat", timeout.Token, observe: true))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                viewer.ReadCompactionAsync("fixture-chat", timeout.Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                viewer.ElideAsync("fixture-chat", timeout.Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                CollectAsync(viewer, "fixture-chat", ContextRebuild.Full));
            Assert.Empty(paths);
        }
        using (var owner = await AttachAsync("other-chat", timeout.Token, observe: false))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                owner.ReadCompactionAsync("fixture-chat", timeout.Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                owner.ElideAsync("fixture-chat", timeout.Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                CollectAsync(owner, "fixture-chat", ContextRebuild.Full));
            Assert.Empty(paths);
        }
        Assert.Empty(compactionRequests);
        Assert.Empty(elideRequests);
        Assert.Empty(regenRequests);
    }

    [Fact]
    public async Task PendingReadStopsOnCallerCancellationWithoutRetry()
    {
        compaction.Hang = true;
        using var caller = new CancellationTokenSource();
        using var session = await AgentSession.AttachAsync(address, timeout.Token);

        var pending = session.ReadCompactionAsync("fixture-chat", caller.Token);
        while (compactionRequests.IsEmpty) await Task.Delay(50, timeout.Token);
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

        Assert.Single(compactionRequests);
        Assert.Equal([CompactionPath], paths);
        AssertSingleTimeout(compactionTimeouts, minimumMilliseconds: 1_000);
    }

    [Fact]
    public async Task PendingRebuildStopsOnCallerCancellationWithoutRetry()
    {
        regen.Hang = true;
        using var caller = new CancellationTokenSource();
        using var session = await AgentSession.AttachAsync(address, timeout.Token);

        var collected = new List<ContextProgress>();
        var pending = Task.Run(async () =>
        {
            await foreach (var progress in session.RebuildAsync("fixture-chat", ContextRebuild.Full, caller.Token))
                collected.Add(progress);
        }, timeout.Token);
        while (regenRequests.IsEmpty) await Task.Delay(50, timeout.Token);
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(timeout.Token));

        Assert.Single(regenRequests);
        Assert.Equal([RegenPath], paths);
        Assert.Empty(collected);
        Assert.Equal("", Assert.Single(regenTimeouts));
    }

    private static async Task<List<ContextProgress>> CollectAsync(
        IContextMaintenanceSession session, string chat, ContextRebuild mode)
    {
        var collected = new List<ContextProgress>();
        await foreach (var progress in session.RebuildAsync(chat, mode, default))
            collected.Add(progress);
        return collected;
    }

    private async Task<AgentSession> AttachAsync(string conversation, CancellationToken token, bool observe)
    {
        var tokenFile = Path.Combine(root, $"token-{conversation}");
        var pinFile = Path.Combine(root, $"pin-{conversation}.json");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var writer = new StreamWriter(tokenFile, options))
            await writer.WriteAsync(new string('a', 64));
        await File.WriteAllTextAsync(pinFile, JsonSerializer.Serialize(new
        {
            Endpoint = address, TokenFile = tokenFile, Conversation = conversation, Epoch = "fixture-epoch",
            Identity = new { Host = "fixture-host", Build = "fixture-build", Contract = "fixture-contract", Schema = 1, Store = "fixture-store" }
        }), token);
        return await AgentSession.AttachPinnedAsync(pinFile, token, observe);
    }

    private static void AssertSingleTimeout(ConcurrentQueue<string> timeouts, long minimumMilliseconds)
    {
        var value = Assert.Single(timeouts);
        Assert.NotEmpty(value);
        var scale = value[^1] switch { 'S' => 1000, 'm' => 1, _ => throw new FormatException() };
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
