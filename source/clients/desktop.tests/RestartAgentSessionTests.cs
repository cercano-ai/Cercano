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
public sealed class RestartAgentSessionTests : IAsyncLifetime
{
    private const string ShutdownPath = "/agent.Agent/ShutdownAgent";
    private const string PolicyPath = "/agent.Agent/GetCredentialPolicy";
    private const string IdentityPath = "/agent.Agent/GetDevelopmentHostIdentity";
    private const string RetainedPath = "/agent.Agent/CheckRetainedSession";
    private const string AttachPath = "/agent.Agent/AttachConversation";

    private sealed class Script
    {
        public Wire.ShutdownAgentResponse? ShutdownReply;
        public StatusCode Status = StatusCode.OK;
        public bool Hang;
    }

    private readonly AgentSessionTests.CredentialEnvironment environment = new(null);
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
    private readonly string root = Directory.CreateTempSubdirectory("restart-fixture-").FullName;
    private readonly Script script = new();
    private readonly ConcurrentQueue<Wire.ShutdownAgentRequest> shutdowns = new();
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
            case ShutdownPath:
                paths.Enqueue(ShutdownPath);
                timeouts.Enqueue(context.Request.Headers["grpc-timeout"].ToString());
                shutdowns.Enqueue(await ReadUnaryAsync(context.Request, Wire.ShutdownAgentRequest.Parser, token));
                await RunUnaryAsync(response, token, script.ShutdownReply!);
                return;
            default:
                response.Headers["grpc-status"] = "12";
                return;
        }
    }

    private async Task RunUnaryAsync(HttpResponse response, CancellationToken token, IMessage reply)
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
        await WriteUnaryAsync(response, reply, token);
    }

    [Fact]
    public async Task ShutdownSendsTheReasonOnceWithoutAStatusProbe()
    {
        script.ShutdownReply = new Wire.ShutdownAgentResponse
        { Accepted = true, Complete = true, Phase = "complete" };
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        Assert.Equal(RestartAgentOutcome.Succeeded,
            await session.RestartAgentAsync("rebuild the agent", timeout.Token));
        Assert.Equal(new Wire.ShutdownAgentRequest { Reason = "rebuild the agent", StatusOnly = false },
            Assert.Single(shutdowns));
        Assert.Equal([ShutdownPath], paths);
        AssertSingleTimeout(timeouts, minimumMilliseconds: 2_000);
    }

    [Theory]
    [InlineData(false, true, "complete", RestartAgentOutcome.Rejected)]
    [InlineData(true, false, "complete", RestartAgentOutcome.Incomplete)]
    [InlineData(true, true, "stopping", RestartAgentOutcome.Incomplete)]
    [InlineData(true, true, "failed", RestartAgentOutcome.Incomplete)]
    [InlineData(true, true, "complete", RestartAgentOutcome.Succeeded)]
    public async Task ShutdownResponsesMapToTheTypedOutcome(bool accepted, bool complete, string phase,
        RestartAgentOutcome expected)
    {
        script.ShutdownReply = new Wire.ShutdownAgentResponse
        { Accepted = accepted, Complete = complete, Phase = phase };
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        Assert.Equal(expected, await session.RestartAgentAsync("user-requested restart", timeout.Token));
        Assert.Single(shutdowns);
    }

    [Fact]
    public async Task RpcErrorsReturnAFixedFailureWithoutRetryOrRawText()
    {
        script.Status = StatusCode.Unavailable;
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        Assert.Equal(RestartAgentOutcome.Failed, await session.RestartAgentAsync("user-requested restart", timeout.Token));

        Assert.Single(shutdowns);
        Assert.Equal([ShutdownPath], paths);
    }

    [Fact]
    public async Task PendingShutdownStopsOnCallerCancellationWithoutRetry()
    {
        script.Hang = true;
        using var caller = new CancellationTokenSource();
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        var pending = session.RestartAgentAsync("user-requested restart", caller.Token);
        while (shutdowns.IsEmpty) await Task.Delay(50, timeout.Token);
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

        Assert.Single(shutdowns);
        Assert.Equal([ShutdownPath], paths);
        AssertSingleTimeout(timeouts, minimumMilliseconds: 2_000);
    }

    [Fact]
    public async Task ViewerRefusalHappensBeforeAnyRpc()
    {
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: true);

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.RestartAgentAsync("user-requested restart", timeout.Token));
        Assert.Equal("Read-only viewer.", refusal.Message);
        Assert.Empty(shutdowns);
        Assert.Empty(paths);
        Assert.True(session.Pinned);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task BlankReasonsAreRefusedWithoutAnRpc(string reason)
    {
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        await Assert.ThrowsAnyAsync<ArgumentException>(() => session.RestartAgentAsync(reason, timeout.Token));
        Assert.Empty(shutdowns);
        Assert.Empty(paths);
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

    private static async Task WriteUnaryAsync(HttpResponse response, IMessage message, CancellationToken token)
    {
        var payload = message.ToByteArray();
        var header = new byte[5]; // Uncompressed flag followed by big-endian message length.
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), payload.Length);
        await response.Body.WriteAsync(header, token);
        await response.Body.WriteAsync(payload, token);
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
