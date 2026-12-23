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
public sealed class NextPromptSessionTests : IAsyncLifetime
{
    private const string PolicyPath = "/agent.Agent/GetCredentialPolicy";
    private const string IdentityPath = "/agent.Agent/GetDevelopmentHostIdentity";
    private const string RetainedPath = "/agent.Agent/CheckRetainedSession";
    private const string AttachPath = "/agent.Agent/AttachConversation";
    private const string SuggestPath = "/agent.Agent/SuggestNextPrompt";

    private sealed class Script
    {
        public Wire.SuggestNextPromptResponse? Reply;
        public StatusCode Status = StatusCode.OK;
        public bool Hang;
    }

    private readonly AgentSessionTests.CredentialEnvironment environment = new(null);
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
    private readonly string root = Directory.CreateTempSubdirectory("next-prompt-fixture-").FullName;
    private readonly Script suggest = new();
    private readonly ConcurrentQueue<Wire.SuggestNextPromptRequest> requests = new();
    private readonly ConcurrentQueue<string> paths = new();
    private readonly ConcurrentQueue<string> timeouts = new();
    // AttachAsync writes files with FileMode.CreateNew, so repeated attaches of the same
    // conversation within one test need unique file names.
    private int attachCount;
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
            case SuggestPath:
                paths.Enqueue(SuggestPath);
                timeouts.Enqueue(context.Request.Headers["grpc-timeout"].ToString());
                requests.Enqueue(await ReadUnaryAsync(context.Request, Wire.SuggestNextPromptRequest.Parser, token));
                await RunUnaryAsync(response, token, suggest.Reply!);
                return;
            default:
                response.Headers["grpc-status"] = "12";
                return;
        }
    }

    private async Task RunUnaryAsync(HttpResponse response, CancellationToken token, IMessage? reply)
    {
        if (suggest.Hang)
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) { }
            return;
        }
        if (suggest.Status != StatusCode.OK)
        {
            response.Headers["grpc-status"] = ((int)suggest.Status).ToString();
            return;
        }
        await WriteUnaryAsync(response, reply!, token);
    }

    [Fact]
    public async Task SuggestNextSendsOneRequestWithinTheTerminalDeadline()
    {
        suggest.Reply = new Wire.SuggestNextPromptResponse { Suggestion = "  next: summarize findings  " };
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        // The terminal trims the suggestion (source/clients/cli/internal/ui/model.go:933).
        Assert.Equal("next: summarize findings", await session.SuggestNextAsync("fixture-chat", timeout.Token));
        Assert.Equal(new Wire.SuggestNextPromptRequest { ConversationId = "fixture-chat" }, Assert.Single(requests));
        Assert.Equal([SuggestPath], paths);
        AssertSingleTimeout(timeouts, minimumMilliseconds: 5_000);
    }

    [Fact]
    public async Task SuggestNextMapsAnyErrorToEmptyWithExactlyOneRequest()
    {
        suggest.Status = StatusCode.Unavailable;
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        // As the terminal: an error means "no suggestion" (source/clients/cli/internal/ui/model.go:933).
        Assert.Equal("", await session.SuggestNextAsync("fixture-chat", timeout.Token));
        Assert.Single(requests);
        Assert.Equal([SuggestPath], paths);
    }

    [Fact]
    public async Task ViewerAndWrongPinnedConversationAnswerEmptyWithoutAnyRpc()
    {
        using (var viewer = await AttachAsync("fixture-chat", timeout.Token, observe: true))
            Assert.Equal("", await viewer.SuggestNextAsync("fixture-chat", timeout.Token));
        using (var owner = await AttachAsync("other-chat", timeout.Token, observe: false))
            Assert.Equal("", await owner.SuggestNextAsync("fixture-chat", timeout.Token));

        Assert.Empty(requests);
        Assert.Empty(paths);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task BlankChatAnswersEmptyWithoutAnyRpc(string chat)
    {
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        Assert.Equal("", await session.SuggestNextAsync(chat, timeout.Token));

        Assert.Empty(requests);
        Assert.Empty(paths);
    }

    [Fact]
    public async Task PendingSuggestStopsOnCallerCancellationWithoutRetry()
    {
        suggest.Hang = true;
        using var caller = new CancellationTokenSource();
        using var session = await AttachAsync("fixture-chat", timeout.Token, observe: false);

        var pending = session.SuggestNextAsync("fixture-chat", caller.Token);
        while (requests.IsEmpty) await Task.Delay(50, timeout.Token);
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

        Assert.Single(requests);
        Assert.Equal([SuggestPath], paths);
        AssertSingleTimeout(timeouts, minimumMilliseconds: 5_000);
    }

    [Fact]
    public async Task OversizeOrNulSuggestionsAnswerEmpty()
    {
        suggest.Reply = new Wire.SuggestNextPromptResponse { Suggestion = new string('x', 2_001) };
        using (var session = await AttachAsync("fixture-chat", timeout.Token, observe: false))
            Assert.Equal("", await session.SuggestNextAsync("fixture-chat", timeout.Token));
        suggest.Reply = new Wire.SuggestNextPromptResponse { Suggestion = "fine\0with-nul" };
        using (var session = await AttachAsync("fixture-chat", timeout.Token, observe: false))
            Assert.Equal("", await session.SuggestNextAsync("fixture-chat", timeout.Token));

        Assert.Equal(2, requests.Count);
    }

    private async Task<AgentSession> AttachAsync(string conversation, CancellationToken token, bool observe)
    {
        var tokenFile = Path.Combine(root, $"token-{conversation}-{Interlocked.Increment(ref attachCount)}");
        var pinFile = Path.Combine(root, $"pin-{conversation}-{attachCount}.json");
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
