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
public sealed class ExportSessionTests : IAsyncLifetime
{
    private const string ContextPath = "/agent.Agent/ExportContext";
    private const string TrajectoryPath = "/agent.Agent/ExportTrajectory";
    private const string PolicyPath = "/agent.Agent/GetCredentialPolicy";
    private const string IdentityPath = "/agent.Agent/GetDevelopmentHostIdentity";
    private const string RetainedPath = "/agent.Agent/CheckRetainedSession";
    private const string AttachPath = "/agent.Agent/AttachConversation";

    private sealed class Script
    {
        public Wire.ExportContextResponse? ContextReply;
        public List<Wire.ExportTrajectoryEvent> Frames = [];
        public StatusCode Status = StatusCode.OK;
        public bool Hang;
    }

    private readonly AgentSessionTests.CredentialEnvironment environment = new(null);
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
    private readonly string root = Directory.CreateTempSubdirectory("export-fixture-").FullName;
    private readonly Script script = new();
    private readonly ConcurrentQueue<Wire.ExportContextRequest> contexts = new();
    private readonly ConcurrentQueue<Wire.ExportTrajectoryRequest> trajectories = new();
    private readonly ConcurrentQueue<string> paths = new();
    private readonly ConcurrentQueue<string> timeouts = new();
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
            case ContextPath:
                paths.Enqueue(ContextPath);
                timeouts.Enqueue(context.Request.Headers["grpc-timeout"].ToString());
                contexts.Enqueue(await ReadUnaryAsync(context.Request, Wire.ExportContextRequest.Parser, token));
                await RunUnaryAsync(response, token, script.ContextReply!);
                return;
            case TrajectoryPath:
                paths.Enqueue(TrajectoryPath);
                trajectories.Enqueue(await ReadUnaryAsync(context.Request, Wire.ExportTrajectoryRequest.Parser, token));
                await RunStreamAsync(response, token);
                return;
            default:
                response.Headers["grpc-status"] = "12";
                return;
        }
    }

    private async Task RunUnaryAsync(HttpResponse response, CancellationToken token, IMessage? reply)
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
        await WriteUnaryAsync(response, reply!, token);
    }

    private async Task RunStreamAsync(HttpResponse response, CancellationToken token)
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
        foreach (var frame in script.Frames) await WriteMessageAsync(response, frame, token);
        response.AppendTrailer("grpc-status", "0");
        await response.Body.FlushAsync(token);
    }

    [Fact]
    public async Task ExportContextReturnsTheConversationJson()
    {
        script.ContextReply = new Wire.ExportContextResponse { Json = "[{\"role\":\"user\"}]" };
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        Assert.Equal("[{\"role\":\"user\"}]", await session.ExportContextAsync("fixture-chat", timeout.Token));
        Assert.Equal(new Wire.ExportContextRequest { ConversationId = "fixture-chat" }, Assert.Single(contexts));
        Assert.Equal([ContextPath], paths);
        AssertSingleTimeout(timeouts, minimumMilliseconds: 9_000);
    }

    [Fact]
    public async Task ExportTrajectoryYieldsProgressAndStopsAtTheCompletedFrame()
    {
        script.Frames =
        [
            new Wire.ExportTrajectoryEvent { Progress = new Wire.ExportTrajectoryProgress { Phase = "collect", Message = "secret-progress" } },
            new Wire.ExportTrajectoryEvent { Warning = new Wire.ExportTrajectoryWarning { Code = "redact", Message = "secret-warning" } },
            new Wire.ExportTrajectoryEvent { Completed = new Wire.ExportTrajectoryCompleted { OutputPath = "/tmp/out.zip", ArtifactCount = 3, SubagentCount = 12 } }
        ];
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        var events = new List<Wire.ExportTrajectoryEvent>();
        await foreach (var frame in session.ExportTrajectoryAsync("fixture-chat", "/tmp/out.zip", false, timeout.Token))
            events.Add(frame);
        Assert.Equal(3, events.Count);
        Assert.Equal("collect", events[0].Progress.Phase);
        Assert.Equal(Wire.ExportTrajectoryEvent.PayloadOneofCase.Warning, events[1].PayloadCase);
        Assert.Equal(Wire.ExportTrajectoryEvent.PayloadOneofCase.Completed, events[^1].PayloadCase);
        Assert.Equal("/tmp/out.zip", events[^1].Completed.OutputPath);
        Assert.Equal(3, events[^1].Completed.ArtifactCount);
        Assert.Equal(12, events[^1].Completed.SubagentCount);
        Assert.Equal(new Wire.ExportTrajectoryRequest { ConversationId = "fixture-chat", OutPath = "/tmp/out.zip", Overwrite = false },
            Assert.Single(trajectories));
        Assert.Equal([TrajectoryPath], paths);
    }

    [Fact]
    public async Task TrajectoryWithoutATerminalFrameEndsWithAFixedMessage()
    {
        script.Frames =
        [
            new Wire.ExportTrajectoryEvent { Progress = new Wire.ExportTrajectoryProgress { Phase = "collect" } }
        ];
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        var error = await Assert.ThrowsAsync<IOException>(() => DrainAsync(session, "fixture-chat", "/tmp/out.zip"));
        Assert.Equal("Trajectory export ended early.", error.Message);
        Assert.Single(trajectories);
    }

    [Fact]
    public async Task TrajectoryWithFramesAfterTheTerminalFrameEndsWithAFixedMessage()
    {
        script.Frames =
        [
            new Wire.ExportTrajectoryEvent { Completed = new Wire.ExportTrajectoryCompleted { OutputPath = "/tmp/out.zip" } },
            new Wire.ExportTrajectoryEvent { Progress = new Wire.ExportTrajectoryProgress { Phase = "late" } }
        ];
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => DrainAsync(session, "fixture-chat", "/tmp/out.zip"));
        Assert.Equal("Trajectory export sent frames after the terminal frame.", error.Message);
        Assert.Single(trajectories);
    }

    [Fact]
    public async Task FailedTerminalFrameNeverSurfacesServerError()
    {
        script.Frames =
        [
            new Wire.ExportTrajectoryEvent { Failed = new Wire.ExportTrajectoryFailed { Code = "zip", Message = "secret-detail" } }
        ];
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => DrainAsync(session, "fixture-chat", "/tmp/out.zip"));
        Assert.Equal("Trajectory export failed.", error.Message);
        Assert.DoesNotContain("secret-detail", error.Message);
        Assert.Single(trajectories);
    }

    [Fact]
    public async Task UnavailableSurfacesAfterExactlyOneRequest()
    {
        script.Status = StatusCode.Unavailable;
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        await Assert.ThrowsAsync<RpcException>(() => session.ExportContextAsync("fixture-chat", timeout.Token));
        await Assert.ThrowsAsync<RpcException>(() => DrainAsync(session, "fixture-chat", "/tmp/out.zip"));

        Assert.Single(contexts);
        Assert.Single(trajectories);
        Assert.Equal([ContextPath, TrajectoryPath], paths);
    }

    [Fact]
    public async Task ViewerAndWrongPinnedConversationRefuseBeforeAnyRpc()
    {
        using (var viewer = await AttachAsync("fixture-chat", timeout.Token, observe: true))
        {
            var contextRefusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                viewer.ExportContextAsync("fixture-chat", timeout.Token));
            var trajectoryRefusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DrainAsync(viewer, "fixture-chat", "/tmp/out.zip"));
            Assert.Equal("Read-only viewer.", contextRefusal.Message);
            Assert.Equal("Read-only viewer.", trajectoryRefusal.Message);
            Assert.Empty(contexts);
            Assert.Empty(trajectories);
            Assert.Empty(paths);
        }
        using (var owner = await AttachAsync("other-chat", timeout.Token, observe: false))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                owner.ExportContextAsync("fixture-chat", timeout.Token));
            var trajectoryRefusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DrainAsync(owner, "fixture-chat", "/tmp/out.zip"));
            Assert.Equal("Wrong pinned conversation.", trajectoryRefusal.Message);
            Assert.Empty(contexts);
            Assert.Empty(trajectories);
            Assert.Empty(paths);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task InvalidChatArgumentsAreRefusedWithoutAnRpc(string chat)
    {
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        await Assert.ThrowsAnyAsync<ArgumentException>(() => session.ExportContextAsync(chat, timeout.Token));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => DrainAsync(session, chat, "/tmp/out.zip"));

        Assert.Empty(contexts);
        Assert.Empty(trajectories);
        Assert.Empty(paths);
    }

    [Fact]
    public async Task PendingContextStopsOnCallerCancellationWithoutRetry()
    {
        script.Hang = true;
        using var caller = new CancellationTokenSource();
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        var pending = session.ExportContextAsync("fixture-chat", caller.Token);
        while (contexts.IsEmpty) await Task.Delay(50, timeout.Token);
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

        Assert.Single(contexts);
        Assert.Equal([ContextPath], paths);
        AssertSingleTimeout(timeouts, minimumMilliseconds: 9_000);
    }

    [Fact]
    public async Task PendingTrajectoryStopsOnCallerCancellationWithoutRetry()
    {
        script.Hang = true;
        using var caller = new CancellationTokenSource();
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        var pending = DrainAsync(session, "fixture-chat", "/tmp/out.zip", caller.Token);
        while (trajectories.IsEmpty) await Task.Delay(50, timeout.Token);
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

        Assert.Single(trajectories);
        Assert.Equal([TrajectoryPath], paths);
    }

    private static async Task DrainAsync(AgentSession session, string chat, string path, CancellationToken? token = null)
    {
        var caller = token ?? CancellationToken.None;
        await foreach (var frame in session.ExportTrajectoryAsync(chat, path, false, caller)) _ = frame;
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
