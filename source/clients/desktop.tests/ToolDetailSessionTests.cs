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
public sealed class ToolDetailSessionTests : IAsyncLifetime
{
    private const string PolicyPath = "/agent.Agent/GetCredentialPolicy";
    private const string IdentityPath = "/agent.Agent/GetDevelopmentHostIdentity";
    private const string RetainedPath = "/agent.Agent/CheckRetainedSession";
    private const string AttachPath = "/agent.Agent/AttachConversation";
    private const string ToolCallPath = "/agent.Agent/GetToolCall";

    private sealed class Script
    {
        public Wire.GetToolCallResponse? Reply;
        public StatusCode Status = StatusCode.OK;
        public bool Hang;
    }

    private readonly AgentSessionTests.CredentialEnvironment environment = new(null);
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
    private readonly string root = Directory.CreateTempSubdirectory("tool-detail-fixture-").FullName;
    private readonly Script toolCall = new();
    private readonly ConcurrentQueue<Wire.GetToolCallRequest> requests = new();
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
            case ToolCallPath:
                paths.Enqueue(ToolCallPath);
                timeouts.Enqueue(context.Request.Headers["grpc-timeout"].ToString());
                requests.Enqueue(await ReadUnaryAsync(context.Request, Wire.GetToolCallRequest.Parser, token));
                if (toolCall.Hang)
                {
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                    catch (OperationCanceledException) { }
                    return;
                }
                if (toolCall.Status != StatusCode.OK)
                {
                    response.Headers["grpc-status"] = ((int)toolCall.Status).ToString();
                    return;
                }
                await WriteUnaryAsync(response, toolCall.Reply!, token);
                return;
            default:
                response.Headers["grpc-status"] = "12";
                return;
        }
    }

    [Fact]
    public async Task ReadToolCallSendsOneRequestAndMapsTheDetail()
    {
        toolCall.Reply = new Wire.GetToolCallResponse
        { Found = true, ToolName = "bash", ArgsJson = """{"cmd":"ls"}""", Result = "a file", IsError = false, StartLine = 42 };
        using var session = await AgentSession.AttachAsync(address, timeout.Token);

        var detail = await session.ReadToolCallAsync("fixture-chat", "tool-1", timeout.Token);

        Assert.Equal(new ToolCallDetail("bash", """{"cmd":"ls"}""", "a file", false, 42), detail);
        Assert.Equal(new Wire.GetToolCallRequest { ConversationId = "fixture-chat", ToolUseId = "tool-1" },
            Assert.Single(requests));
        Assert.Equal([ToolCallPath], paths);
        AssertSingleTimeout(timeouts, minimumMilliseconds: 4_000);
    }

    [Fact]
    public async Task FoundFalseReturnsNullWithoutAnError()
    {
        toolCall.Reply = new Wire.GetToolCallResponse { Found = false };
        using var session = await AgentSession.AttachAsync(address, timeout.Token);

        Assert.Null(await session.ReadToolCallAsync("fixture-chat", "tool-1", timeout.Token));
        Assert.Single(requests);
        Assert.Equal([ToolCallPath], paths);
    }

    [Theory]
    [InlineData(ToolDetailSessionTests.UnavailableStatus)]
    [InlineData(ToolDetailSessionTests.DeadlineStatus)]
    public async Task FailingCallsAreNotRetried(StatusCode status)
    {
        toolCall.Status = status;
        using var session = await AgentSession.AttachAsync(address, timeout.Token);

        await Assert.ThrowsAnyAsync<RpcException>(() => session.ReadToolCallAsync("fixture-chat", "tool-1", timeout.Token));

        Assert.Single(requests);
        Assert.Equal([ToolCallPath], paths);
    }

    private const StatusCode UnavailableStatus = StatusCode.Unavailable;
    private const StatusCode DeadlineStatus = StatusCode.DeadlineExceeded;

    [Theory]
    [InlineData("", "tool-1")]
    [InlineData(" \t", "tool-1")]
    [InlineData("fixture-chat", "")]
    [InlineData("fixture-chat", " ")]
    public async Task InvalidArgumentsAreRefusedWithoutAnRpc(string chat, string toolUseId)
    {
        using var session = await AgentSession.AttachAsync(address, timeout.Token);

        await Assert.ThrowsAnyAsync<ArgumentException>(() => session.ReadToolCallAsync(chat, toolUseId, timeout.Token));

        Assert.Empty(requests);
        Assert.Empty(paths);
    }

    [Fact]
    public async Task ViewerAndWrongPinnedConversationRefuseBeforeAnyRpc()
    {
        using (var viewer = await AttachAsync("fixture-chat", timeout.Token, observe: true))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                viewer.ReadToolCallAsync("fixture-chat", "tool-1", timeout.Token));
            Assert.Empty(requests);
            Assert.Empty(paths);
        }
        using (var owner = await AttachAsync("other-chat", timeout.Token, observe: false))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                owner.ReadToolCallAsync("fixture-chat", "tool-1", timeout.Token));
            Assert.Empty(requests);
            Assert.Empty(paths);
        }
    }

    [Fact]
    public async Task ChildReadSendsTheChildConversationAndKeepsTheParentOwnerRule()
    {
        toolCall.Reply = new Wire.GetToolCallResponse { Found = true, ToolName = "bash", ArgsJson = "{}", Result = "ok" };
        using (var owner = await AttachAsync("parent-chat", timeout.Token, observe: false))
        {
            Assert.Equal(new ToolCallDetail("bash", "{}", "ok", false, 0),
                await owner.ReadChildToolCallAsync("parent-chat", "child-chat", "tool-1", timeout.Token));
            Assert.Equal(new Wire.GetToolCallRequest { ConversationId = "child-chat", ToolUseId = "tool-1" }, Assert.Single(requests));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                owner.ReadChildToolCallAsync("other-chat", "child-chat", "tool-1", timeout.Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                owner.ReadChildToolCallAsync("parent-chat", "parent-chat", "tool-1", timeout.Token));
        }
        using (var viewer = await AttachAsync("viewed-chat", timeout.Token, observe: true))
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                viewer.ReadChildToolCallAsync("viewed-chat", "child-chat", "tool-1", timeout.Token));
        Assert.Single(requests);
    }

    [Fact]
    public async Task PendingReadStopsOnCallerCancellationWithoutRetry()
    {
        toolCall.Hang = true;
        using var caller = new CancellationTokenSource();
        using var session = await AgentSession.AttachAsync(address, timeout.Token);

        var pending = session.ReadToolCallAsync("fixture-chat", "tool-1", caller.Token);
        while (requests.IsEmpty) await Task.Delay(50, timeout.Token);
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

        Assert.Single(requests);
        Assert.Equal([ToolCallPath], paths);
        AssertSingleTimeout(timeouts, minimumMilliseconds: 4_000);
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
