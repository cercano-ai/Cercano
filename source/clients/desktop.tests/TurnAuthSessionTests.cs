using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

[Collection("Credential environment")]
public sealed class TurnAuthSessionTests
{
    private const string Reauth = "/agent.Agent/ReauthenticateCloud";
    private const string Resolve = "/agent.Agent/ResolveAuthentication";
    private const string Chat = "fixture-chat";
    private const string Request = "fixture-request";
    private const string Profile = "fixture-profile";
    private const string Url = "https://login.example.invalid/authorize";
    private const string Manual = "https://login.example.invalid/manual";
    private const string LoginId = "fixture-login";
    private const string Code = "FIXTURE-CODE";

    private static Wire.AuthenticationRequired Challenge(string provider = "anthropic") => new()
    {
        ConversationId = Chat, RequestId = Request, ProfileName = Profile, Provider = provider,
        Fallback = "fixture-fallback", RetrySafe = true
    };

    [Theory]
    [InlineData("anthropic", true)]
    [InlineData("openai-responses", false)]
    public async Task ReauthUsesDedicatedRpcWithFreshAttemptsAndMapsSteps(string provider, bool ok)
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var calls = new ConcurrentQueue<string>();
        var requests = new ConcurrentQueue<Wire.CloudReauthenticationRequest>();
        await using var fixture = await StartAsync(async ctx =>
        {
            calls.Enqueue(ctx.Request.Path.Value!);
            if (ctx.Request.Path != Reauth) { ctx.Response.Headers["grpc-status"] = "12"; return; }
            var request = await ReadAsync(ctx, Wire.CloudReauthenticationRequest.Parser);
            requests.Enqueue(request);
            var frame = new Wire.CloudLoginEvent { ProfileName = request.ProfileName, AttemptId = request.AttemptId, Provider = provider };
            if (provider == "anthropic")
            {
                frame.AuthorizeUrl = Url;
                frame.ManualAuthorizeUrl = Manual;
                frame.LoginId = LoginId;
            }
            else
            {
                frame.VerificationUrl = Url;
                frame.UserCode = Code;
            }
            await WriteAsync(ctx, frame);
            await WriteAsync(ctx, new Wire.CloudLoginEvent
            {
                ProfileName = request.ProfileName, AttemptId = request.AttemptId, Provider = provider,
                Done = true, Ok = ok, Error = ok ? "" : "fixture-private-detail"
            });
            ctx.Response.AppendTrailer("grpc-status", "0");
        }, timeout.Token);
        using var session = await AgentSession.AttachAsync(Address(fixture), timeout.Token);
        ITurnAuthSession auth = session;
        Assert.True(auth.CanLogin);
        var challenge = Challenge(provider);
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(new[]
            {
                provider == "anthropic" ? new LoginStep(Url, Manual, "", LoginId, false, false) : new LoginStep(Url, "", Code, "", false, false),
                new LoginStep("", "", "", "", true, ok)
            }, await CollectAsync(auth.ReauthenticateAsync(challenge, timeout.Token)));
        }
        Assert.Equal(new[] { Reauth, Reauth }, calls.ToArray());
        Assert.All(requests, req =>
        {
            Assert.Equal(Profile, req.ProfileName);
            Assert.InRange(req.AttemptId.Length, 1, 128);
        });
        Assert.Equal(2, requests.Select(req => req.AttemptId).Distinct().Count());
    }

    [Theory]
    [InlineData("profile")]
    [InlineData("attempt")]
    [InlineData("unsupported")]
    [InlineData("incomplete")]
    public async Task ReauthFailsClosedWithoutOnboarding(string failure)
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var calls = new ConcurrentQueue<string>();
        await using var fixture = await StartAsync(async ctx =>
        {
            calls.Enqueue(ctx.Request.Path.Value!);
            if (ctx.Request.Path != Reauth || failure == "unsupported")
            {
                ctx.Response.Headers["grpc-status"] = "12";
                ctx.Response.Headers["grpc-message"] = "fixture-private-detail";
                return;
            }
            var request = await ReadAsync(ctx, Wire.CloudReauthenticationRequest.Parser);
            await WriteAsync(ctx, new Wire.CloudLoginEvent
            {
                ProfileName = failure == "profile" ? "another-profile" : request.ProfileName,
                AttemptId = failure == "attempt" ? "another-attempt" : request.AttemptId,
                Provider = "anthropic", AuthorizeUrl = Url
            });
            ctx.Response.AppendTrailer("grpc-status", "0");
        }, timeout.Token);
        using var session = await AgentSession.AttachAsync(Address(fixture), timeout.Token);
        await using var steps = session.ReauthenticateAsync(Challenge(), timeout.Token).GetAsyncEnumerator();
        if (failure == "incomplete") Assert.True(await steps.MoveNextAsync());
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => steps.MoveNextAsync().AsTask());
        Assert.DoesNotContain("fixture-private-detail", error.Message);
        Assert.Equal(Reauth, Assert.Single(calls));
    }

    [Theory]
    [InlineData("fallback", true)]
    [InlineData("cancel", true)]
    [InlineData("fallback", false)]
    public async Task DecisionUsesExactScopeAndReturnsRpcOutcome(string decision, bool accepted)
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var calls = new ConcurrentQueue<(string, Wire.AuthenticationDecisionRequest)>();
        await using var fixture = await StartAsync(async ctx =>
        {
            calls.Enqueue((ctx.Request.Path.Value!, await ReadAsync(ctx, Wire.AuthenticationDecisionRequest.Parser)));
            if (accepted) await WriteAsync(ctx, new Wire.AuthenticationDecisionResponse());
            else await ctx.Response.StartAsync(ctx.RequestAborted);
            ctx.Response.AppendTrailer("grpc-status", accepted ? "0" : "9");
        }, timeout.Token);
        using var session = await AgentSession.AttachAsync(Address(fixture), timeout.Token);
        Assert.Equal(accepted, await session.DecideAuthAsync(Challenge(), decision, timeout.Token));
        Assert.Equal((Resolve, new Wire.AuthenticationDecisionRequest { ConversationId = Chat, RequestId = Request, Decision = decision }),
            Assert.Single(calls));
    }

    [Fact]
    public async Task CancellingEnumerationCancelsReauthRpc()
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stop = new CancellationTokenSource();
        var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = await StartAsync(async ctx =>
        {
            Assert.Equal(Reauth, ctx.Request.Path.Value);
            var request = await ReadAsync(ctx, Wire.CloudReauthenticationRequest.Parser);
            using var registration = ctx.RequestAborted.Register(() => aborted.TrySetResult());
            await WriteAsync(ctx, new Wire.CloudLoginEvent
            {
                ProfileName = request.ProfileName, AttemptId = request.AttemptId, Provider = "anthropic", AuthorizeUrl = Url
            });
            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            try { await Task.Delay(Timeout.Infinite, ctx.RequestAborted); }
            catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested) { }
        }, timeout.Token);
        using var session = await AgentSession.AttachAsync(Address(fixture), timeout.Token);
        await using var steps = session.ReauthenticateAsync(Challenge(), timeout.Token).GetAsyncEnumerator(stop.Token);
        Assert.True(await steps.MoveNextAsync());
        var pending = steps.MoveNextAsync().AsTask();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await aborted.Task.WaitAsync(timeout.Token);
    }

    [Theory]
    [InlineData("", Request)]
    [InlineData(Chat, " ")]
    public async Task MissingScopeSendsNoTurnAuthCalls(string chat, string requestId)
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token);
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);
        var challenge = Challenge();
        challenge.ConversationId = chat;
        challenge.RequestId = requestId;
        await Assert.ThrowsAsync<ArgumentException>(() => CollectAsync(session.ReauthenticateAsync(challenge, timeout.Token)));
        await Assert.ThrowsAsync<ArgumentException>(() => session.DecideAuthAsync(challenge, "cancel", timeout.Token));
        Assert.Empty(agent.Calls);
    }

    [Fact]
    public async Task ResolvedChallengesAndUnsupportedDecisionsSendNoCalls()
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token);
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);
        var challenge = Challenge();
        await Assert.ThrowsAsync<ArgumentException>(() => session.DecideAuthAsync(challenge, "retry", timeout.Token));
        challenge.Resolved = true;
        await AssertBlockedAsync(session, challenge, timeout.Token);
        Assert.Empty(agent.Calls);
    }

    [Fact]
    public async Task IsolatedSessionSendsNoTurnAuthCalls()
    {
        using var environment = new AgentSessionTests.CredentialEnvironment("1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token, credentialsDisabled: true);
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);
        await AssertBlockedAsync(session, Challenge(), timeout.Token);
        Assert.Equal(LoopbackAgent.PolicyPath, Assert.Single(agent.Calls));
    }

    private sealed class UnixPinTheoryAttribute : TheoryAttribute
    {
        public UnixPinTheoryAttribute()
        {
            if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux())
                Skip = "Pinned sessions require private Unix token files on macOS or Linux.";
        }
    }

    [UnixPinTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ViewerAndWrongPinnedConversationSendNoTurnAuthCalls(bool viewer)
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var identity = new Wire.GetDevelopmentHostIdentityResponse
        {
            HostInstance = "fixture-host", Build = "fixture-build", Contract = "fixture-contract", SchemaVersion = 1
        };
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token, viewer: new(identity));
        var root = Directory.CreateTempSubdirectory("turn-auth-fixture-");
        try
        {
            var tokenFile = Path.Combine(root.FullName, "token");
            var pinFile = Path.Combine(root.FullName, "selection.json");
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var writer = new StreamWriter(tokenFile, options))
                await writer.WriteAsync(new string('a', 64));
            await File.WriteAllTextAsync(pinFile, JsonSerializer.Serialize(new
            {
                Endpoint = agent.Address, TokenFile = tokenFile, Conversation = Chat, Epoch = "fixture-epoch",
                Identity = new
                {
                    Host = identity.HostInstance, identity.Build, identity.Contract,
                    Schema = identity.SchemaVersion, Store = "fixture-store"
                }
            }), timeout.Token);
            using var session = await AgentSession.AttachPinnedAsync(pinFile, timeout.Token, observe: viewer);
            var attachCalls = agent.Calls.ToArray();
            var challenge = Challenge();
            if (!viewer) challenge.ConversationId = "another-chat";
            Assert.Equal(!viewer, session.CanLogin);
            await AssertBlockedAsync(session, challenge, timeout.Token);
            Assert.Equal(attachCalls, agent.Calls.ToArray());
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task AssertBlockedAsync(ITurnAuthSession session, Wire.AuthenticationRequired challenge, CancellationToken token)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => CollectAsync(session.ReauthenticateAsync(challenge, token)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.DecideAuthAsync(challenge, "cancel", token));
    }

    private static async Task<List<LoginStep>> CollectAsync(IAsyncEnumerable<LoginStep> steps)
    {
        var result = new List<LoginStep>();
        await foreach (var step in steps) result.Add(step);
        return result;
    }

    private static async Task<WebApplication> StartAsync(RequestDelegate handle, CancellationToken token)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0, listener => listener.Protocols = HttpProtocols.Http2));
        var app = builder.Build();
        app.Run(ctx =>
        {
            ctx.Response.ContentType = "application/grpc";
            return handle(ctx);
        });
        try { await app.StartAsync(token); return app; }
        catch { await app.DisposeAsync(); throw; }
    }

    private static string Address(WebApplication app) => new Uri(app.Services.GetRequiredService<IServer>()
        .Features.Get<IServerAddressesFeature>()!.Addresses.Single()).Authority;

    private static async Task<T> ReadAsync<T>(HttpContext ctx, MessageParser<T> parser) where T : IMessage<T>
    {
        var header = new byte[5];
        await ctx.Request.Body.ReadExactlyAsync(header, ctx.RequestAborted);
        var length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1));
        Assert.Equal(0, header[0]);
        Assert.InRange(length, 0, 4096);
        var payload = new byte[length];
        await ctx.Request.Body.ReadExactlyAsync(payload, ctx.RequestAborted);
        return parser.ParseFrom(payload);
    }

    private static async Task WriteAsync(HttpContext ctx, IMessage frame)
    {
        var payload = frame.ToByteArray();
        var header = new byte[5];
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), payload.Length);
        await ctx.Response.Body.WriteAsync(header, ctx.RequestAborted);
        await ctx.Response.Body.WriteAsync(payload, ctx.RequestAborted);
    }
}
