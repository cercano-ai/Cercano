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
public sealed class SessionProfileSessionTests : IAsyncLifetime
{
    private const string PolicyPath = "/agent.Agent/GetCredentialPolicy";
    private const string IdentityPath = "/agent.Agent/GetDevelopmentHostIdentity";
    private const string RetainedPath = "/agent.Agent/CheckRetainedSession";
    private const string AttachPath = "/agent.Agent/AttachConversation";
    private const string GetProfilePath = "/agent.Agent/GetSessionProfile";
    private const string SetProfilePath = "/agent.Agent/SetSessionProfile";
    private const string SubscribeEventsPath = "/agent.Agent/SubscribeEvents";

    private sealed class Script
    {
        public Wire.GetSessionProfileResponse? ReadReply;
        public Wire.SetSessionProfileResponse? SetReply;
        public StatusCode Status = StatusCode.OK;
        public bool Hang;
    }

    private readonly AgentSessionTests.CredentialEnvironment environment = new(null);
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
    private readonly string root = Directory.CreateTempSubdirectory("session-profile-fixture-").FullName;
    private readonly Script profile = new();
    private readonly ConcurrentQueue<Wire.GetSessionProfileRequest> reads = new();
    private readonly ConcurrentQueue<Wire.SetSessionProfileRequest> sets = new();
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
            case GetProfilePath:
                paths.Enqueue(GetProfilePath);
                timeouts.Enqueue(context.Request.Headers["grpc-timeout"].ToString());
                reads.Enqueue(await ReadUnaryAsync(context.Request, Wire.GetSessionProfileRequest.Parser, token));
                await RunUnaryAsync(response, token, profile.ReadReply!);
                return;
            case SetProfilePath:
                paths.Enqueue(SetProfilePath);
                timeouts.Enqueue(context.Request.Headers["grpc-timeout"].ToString());
                sets.Enqueue(await ReadUnaryAsync(context.Request, Wire.SetSessionProfileRequest.Parser, token));
                await RunUnaryAsync(response, token, profile.SetReply!);
                return;
            case SubscribeEventsPath:
                paths.Enqueue(SubscribeEventsPath);
                await ReadUnaryAsync(context.Request, Wire.SubscribeEventsRequest.Parser, token);
                await WriteMessageAsync(response, new Wire.ClientEvent
                { ConfigChanged = new() { Field = "cloud_model", Value = "fixture-model" } }, token);
                await WriteMessageAsync(response, new Wire.ClientEvent
                { SessionProfileChanged = new() { ConversationId = "other-chat", Profile = "plan" } }, token);
                await WriteMessageAsync(response, new Wire.ClientEvent
                { SessionProfileChanged = new() { ConversationId = "fixture-chat", Profile = "default" } }, token);
                await response.Body.FlushAsync(token);
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                catch (OperationCanceledException) { }
                return;
            default:
                response.Headers["grpc-status"] = "12";
                return;
        }
    }

    private async Task RunUnaryAsync(HttpResponse response, CancellationToken token, IMessage? reply)
    {
        if (profile.Hang)
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) { }
            return;
        }
        if (profile.Status != StatusCode.OK)
        {
            response.Headers["grpc-status"] = ((int)profile.Status).ToString();
            return;
        }
        await WriteUnaryAsync(response, reply!, token);
    }

    [Fact]
    public async Task ReadProfileMapsDefaultToEmptyAndKeepsAvailable()
    {
        profile.ReadReply = new Wire.GetSessionProfileResponse { Active = "default", Available = { "default", "plan" } };
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        var state = await session.ReadProfileAsync("fixture-chat", timeout.Token);

        Assert.Equal("", state.Active);
        Assert.Equal(["default", "plan"], state.Available);
        Assert.Equal(new Wire.GetSessionProfileRequest { ConversationId = "fixture-chat" }, Assert.Single(reads));
        Assert.Equal([GetProfilePath], paths);
        AssertSingleTimeout(timeouts, minimumMilliseconds: 1_000);
    }

    [Fact]
    public async Task SetProfileOkFalseReturnsFalseWithoutLeakingServerError()
    {
        profile.SetReply = new Wire.SetSessionProfileResponse { Ok = false, Error = "secret-detail" };
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        // The server error text must never surface: the method answers with a bare false.
        Assert.False(await session.SetProfileAsync("fixture-chat", "plan", timeout.Token));
        Assert.Equal(new Wire.SetSessionProfileRequest { Name = "plan", ConversationId = "fixture-chat" }, Assert.Single(sets));
        Assert.Equal([SetProfilePath], paths);
        AssertSingleTimeout(timeouts, minimumMilliseconds: 9_000);
    }

    [Fact]
    public async Task SetProfileFailsOnceOnUnavailableWithoutRetry()
    {
        profile.Status = StatusCode.Unavailable;
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        await Assert.ThrowsAsync<RpcException>(() => session.SetProfileAsync("fixture-chat", "plan", timeout.Token));

        Assert.Single(sets);
        Assert.Equal([SetProfilePath], paths);
    }

    [Fact]
    public async Task ViewerAndWrongPinnedConversationRefuseBeforeAnyRpc()
    {
        using (var viewer = await AttachAsync("fixture-chat", timeout.Token, observe: true))
        {
            var readRefusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                viewer.ReadProfileAsync("fixture-chat", timeout.Token));
            var setRefusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                viewer.SetProfileAsync("fixture-chat", "plan", timeout.Token));
            Assert.Equal("Read-only viewer.", setRefusal.Message);
            Assert.Empty(reads);
            Assert.Empty(sets);
            Assert.Empty(paths);
        }
        using (var owner = await AttachAsync("other-chat", timeout.Token, observe: false))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                owner.ReadProfileAsync("fixture-chat", timeout.Token));
            var setRefusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                owner.SetProfileAsync("fixture-chat", "plan", timeout.Token));
            Assert.Equal("Wrong pinned conversation.", setRefusal.Message);
            Assert.Empty(reads);
            Assert.Empty(sets);
            Assert.Empty(paths);
        }
    }

    [Theory]
    [InlineData("", "plan")]
    [InlineData(" ", "plan")]
    [InlineData("fixture-chat", "")]
    [InlineData("fixture-chat", " ")]
    public async Task InvalidSetArgumentsAreRefusedWithoutAnRpc(string chat, string name)
    {
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        await Assert.ThrowsAnyAsync<ArgumentException>(() => session.SetProfileAsync(chat, name, timeout.Token));

        Assert.Empty(sets);
        Assert.Empty(paths);
    }

    [Fact]
    public async Task PendingSetStopsOnCallerCancellationWithoutRetry()
    {
        profile.Hang = true;
        using var caller = new CancellationTokenSource();
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        var pending = session.SetProfileAsync("fixture-chat", "plan", caller.Token);
        while (sets.IsEmpty) await Task.Delay(50, timeout.Token);
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

        Assert.Single(sets);
        Assert.Equal([SetProfilePath], paths);
        AssertSingleTimeout(timeouts, minimumMilliseconds: 9_000);
    }

    [Fact]
    public async Task ProfileChangesYieldOnlyThisChatAndEndOnCancellation()
    {
        using var caller = new CancellationTokenSource();
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        var enumerator = session.ProfileChanges("fixture-chat", caller.Token).GetAsyncEnumerator();
        Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(timeout.Token));
        // "default" normalizes to "" (source/clients/cli/internal/ui/model.go:658); the
        // config event and the other-chat profile event are both skipped.
        Assert.Equal("", enumerator.Current);
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            while (await enumerator.MoveNextAsync().AsTask().WaitAsync(timeout.Token)) { }
        });
        await enumerator.DisposeAsync();

        Assert.Equal([SubscribeEventsPath], paths);
    }

    [Fact]
    public async Task ModeChangesMarkTheSubscriptionThenYieldOnlyThePinnedChat()
    {
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);
        var seen = new List<(string, string)>();
        await foreach (var change in ((IChatModeFeed)session).ModeChanges(timeout.Token))
        {
            seen.Add(change);
            if (seen.Count == 2) break;
        }
        Assert.Equal([("", ""), ("fixture-chat", "")], seen);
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
