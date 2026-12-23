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
public sealed class RolloverSessionTests : IAsyncLifetime
{
    private const string PolicyPath = "/agent.Agent/GetCredentialPolicy";
    private const string IdentityPath = "/agent.Agent/GetDevelopmentHostIdentity";
    private const string RetainedPath = "/agent.Agent/CheckRetainedSession";
    private const string AttachPath = "/agent.Agent/AttachConversation";
    private const string AcceptPath = "/agent.Agent/AcceptRollover";
    private const string DeclinePath = "/agent.Agent/DeclineRollover";

    private sealed class Script
    {
        public Wire.AcceptRolloverResponse? AcceptReply;
        public Wire.DeclineRolloverResponse? DeclineReply;
        public StatusCode Status = StatusCode.OK;
        public bool Hang;
    }

    private readonly AgentSessionTests.CredentialEnvironment environment = new(null);
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
    private readonly string root = Directory.CreateTempSubdirectory("rollover-fixture-").FullName;
    private readonly Script rollover = new();
    private readonly ConcurrentQueue<Wire.AcceptRolloverRequest> accepts = new();
    private readonly ConcurrentQueue<Wire.DeclineRolloverRequest> declines = new();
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
            case AcceptPath:
                paths.Enqueue(AcceptPath);
                timeouts.Enqueue(context.Request.Headers["grpc-timeout"].ToString());
                accepts.Enqueue(await ReadUnaryAsync(context.Request, Wire.AcceptRolloverRequest.Parser, token));
                await RunUnaryAsync(response, token, rollover.AcceptReply!);
                return;
            case DeclinePath:
                paths.Enqueue(DeclinePath);
                timeouts.Enqueue(context.Request.Headers["grpc-timeout"].ToString());
                declines.Enqueue(await ReadUnaryAsync(context.Request, Wire.DeclineRolloverRequest.Parser, token));
                await RunUnaryAsync(response, token, rollover.DeclineReply!);
                return;
            default:
                response.Headers["grpc-status"] = "12";
                return;
        }
    }

    private async Task RunUnaryAsync(HttpResponse response, CancellationToken token, IMessage? reply)
    {
        if (rollover.Hang)
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) { }
            return;
        }
        if (rollover.Status != StatusCode.OK)
        {
            response.Headers["grpc-status"] = ((int)rollover.Status).ToString();
            return;
        }
        await WriteUnaryAsync(response, reply!, token);
    }

    [Fact]
    public async Task AcceptRolloverReturnsTheNewConversationId()
    {
        rollover.AcceptReply = new Wire.AcceptRolloverResponse { Ok = true, NewConversationId = "fresh-chat" };
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        Assert.Equal("fresh-chat", await session.AcceptRolloverAsync("offer-1", "fixture-chat", timeout.Token));
        Assert.Equal(new Wire.AcceptRolloverRequest { OfferId = "offer-1", ConversationId = "fixture-chat" }, Assert.Single(accepts));
        Assert.Equal([AcceptPath], paths);
        AssertSingleTimeout(timeouts, minimumMilliseconds: 4_000);
    }

    [Fact]
    public async Task AcceptRolloverMapsOkFalseToNullWithoutLeakingServerError()
    {
        rollover.AcceptReply = new Wire.AcceptRolloverResponse { Ok = false, Error = "secret-detail" };
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        // The server error text must never surface (source/clients/cli/internal/ui/model.go:4481).
        Assert.Null(await session.AcceptRolloverAsync("offer-1", "fixture-chat", timeout.Token));
        Assert.Single(accepts);
    }

    [Fact]
    public async Task AcceptRolloverWithEmptyNewConversationIdAnswersNull()
    {
        rollover.AcceptReply = new Wire.AcceptRolloverResponse { Ok = true };
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        Assert.Null(await session.AcceptRolloverAsync("offer-1", "fixture-chat", timeout.Token));
        Assert.Single(accepts);
        Assert.Equal([AcceptPath], paths);
    }

    [Fact]
    public async Task DeclineRolloverForwardsTheOfferWithinTheTerminalDeadline()
    {
        rollover.DeclineReply = new Wire.DeclineRolloverResponse { Ok = true };
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        Assert.True(await session.DeclineRolloverAsync("offer-1", "fixture-chat", timeout.Token));
        Assert.Equal(new Wire.DeclineRolloverRequest { OfferId = "offer-1", ConversationId = "fixture-chat" }, Assert.Single(declines));
        Assert.Equal([DeclinePath], paths);
        AssertSingleTimeout(timeouts, minimumMilliseconds: 4_000);
    }

    [Fact]
    public async Task UnavailableSurfacesAfterExactlyOneRequest()
    {
        rollover.Status = StatusCode.Unavailable;
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        await Assert.ThrowsAsync<RpcException>(() => session.AcceptRolloverAsync("offer-1", "fixture-chat", timeout.Token));
        await Assert.ThrowsAsync<RpcException>(() => session.DeclineRolloverAsync("offer-1", "fixture-chat", timeout.Token));

        Assert.Single(accepts);
        Assert.Single(declines);
        Assert.Equal([AcceptPath, DeclinePath], paths);
    }

    [Fact]
    public async Task ViewerAndWrongPinnedConversationRefuseBeforeAnyRpc()
    {
        using (var viewer = await AttachAsync("fixture-chat", timeout.Token, observe: true))
        {
            var acceptRefusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                viewer.AcceptRolloverAsync("offer-1", "fixture-chat", timeout.Token));
            var declineRefusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                viewer.DeclineRolloverAsync("offer-1", "fixture-chat", timeout.Token));
            Assert.Equal("Read-only viewer.", acceptRefusal.Message);
            Assert.Equal("Read-only viewer.", declineRefusal.Message);
            Assert.Empty(accepts);
            Assert.Empty(declines);
            Assert.Empty(paths);
        }
        using (var owner = await AttachAsync("other-chat", timeout.Token, observe: false))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                owner.AcceptRolloverAsync("offer-1", "fixture-chat", timeout.Token));
            var declineRefusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                owner.DeclineRolloverAsync("offer-1", "fixture-chat", timeout.Token));
            Assert.Equal("Wrong pinned conversation.", declineRefusal.Message);
            Assert.Empty(accepts);
            Assert.Empty(declines);
            Assert.Empty(paths);
        }
    }

    [Theory]
    [InlineData("", "fixture-chat")]
    [InlineData(" ", "fixture-chat")]
    [InlineData("offer-1", "")]
    [InlineData("offer-1", " ")]
    public async Task InvalidArgumentsAreRefusedWithoutAnRpc(string offerId, string chat)
    {
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        await Assert.ThrowsAnyAsync<ArgumentException>(() => session.AcceptRolloverAsync(offerId, chat, timeout.Token));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => session.DeclineRolloverAsync(offerId, chat, timeout.Token));

        Assert.Empty(accepts);
        Assert.Empty(declines);
        Assert.Empty(paths);
    }

    [Fact]
    public async Task PendingAcceptStopsOnCallerCancellationWithoutRetry()
    {
        rollover.Hang = true;
        using var caller = new CancellationTokenSource();
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        var pending = session.AcceptRolloverAsync("offer-1", "fixture-chat", caller.Token);
        while (accepts.IsEmpty) await Task.Delay(50, timeout.Token);
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

        Assert.Single(accepts);
        Assert.Equal([AcceptPath], paths);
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
