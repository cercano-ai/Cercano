using System.Buffers.Binary;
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
public sealed class CloudLoginSessionTests
{
    private const string Prefix = "/agent.Agent/";
    private const string Profile = "fixture-subscription";
    private const string Url = "https://login.example.invalid/authorize";
    private const string ManualUrl = "https://login.example.invalid/manual";
    private const string Id = "fixture-login-id";
    private const string UserCode = "FIXTURE-CODE";
    private const string PastedCode = "fixture-code#fixture-state";

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    public async Task MapsTypedCreateOnlyLoginFrames(bool claude, bool ok, bool setActive)
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var path = Prefix + (claude ? "StartClaudeLogin" : "StartChatGPTLogin");
        var calls = new System.Collections.Concurrent.ConcurrentQueue<(string, IMessage)>();
        await using var fixture = await StartFixtureAsync(async ctx =>
        {
            if (ctx.Request.Path != path)
            {
                ctx.Response.Headers["grpc-status"] = "12";
                return;
            }
            if (claude)
            {
                calls.Enqueue((path, await ReadAsync(ctx, Wire.StartClaudeLoginRequest.Parser)));
                await WriteAsync(ctx, new Wire.StartClaudeLoginEvent { AuthorizeUrl = Url, ManualAuthorizeUrl = ManualUrl, LoginId = Id });
                await WriteAsync(ctx, new Wire.StartClaudeLoginEvent { Done = true, Ok = ok, Error = ok ? "" : "fixture-private-detail" });
            }
            else
            {
                calls.Enqueue((path, await ReadAsync(ctx, Wire.StartChatGPTLoginRequest.Parser)));
                await WriteAsync(ctx, new Wire.StartChatGPTLoginEvent { VerificationUrl = Url, UserCode = UserCode });
                await WriteAsync(ctx, new Wire.StartChatGPTLoginEvent { Done = true, Ok = ok });
            }
            ctx.Response.AppendTrailer("grpc-status", "0");
        }, timeout.Token);
        var address = Address(fixture);
        using var session = await AgentSession.AttachAsync(address, timeout.Token);
        ICloudLoginSession login = session;
        Assert.Equal(address, login.Address);
        Assert.True(login.CanLogin);

        Assert.Equal(new[]
        {
            claude ? new LoginStep(Url, ManualUrl, "", Id, false, false) : new LoginStep(Url, "", UserCode, "", false, false),
            new LoginStep("", "", "", "", true, ok)
        }, await CollectAsync(login.LoginAsync(claude, Profile, setActive, timeout.Token)));
        var call = Assert.Single(calls);
        Assert.Equal(path, call.Item1);
        IMessage expected = claude
            ? new Wire.StartClaudeLoginRequest { ProfileName = Profile, CreateOnly = true, SetActive = setActive }
            : new Wire.StartChatGPTLoginRequest { ProfileName = Profile, CreateOnly = true, SetActive = setActive };
        Assert.Equal(expected, call.Item2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SubmitsExactClaudeCodeAndReturnsAccepted(bool accepted)
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var calls = new System.Collections.Concurrent.ConcurrentQueue<(string, Wire.SubmitClaudeLoginCodeRequest)>();
        await using var fixture = await StartFixtureAsync(async ctx =>
        {
            calls.Enqueue((ctx.Request.Path.Value!, await ReadAsync(ctx, Wire.SubmitClaudeLoginCodeRequest.Parser)));
            await WriteAsync(ctx, new Wire.SubmitClaudeLoginCodeResponse { Accepted = accepted, Error = accepted ? "" : "fixture-private-detail" });
            ctx.Response.AppendTrailer("grpc-status", "0");
        }, timeout.Token);
        using var session = await AgentSession.AttachAsync(Address(fixture), timeout.Token);

        Assert.Equal(accepted, await session.SubmitCodeAsync(Id, PastedCode, timeout.Token));
        Assert.Equal((Prefix + "SubmitClaudeLoginCode", new Wire.SubmitClaudeLoginCodeRequest { LoginId = Id, Code = PastedCode }),
            Assert.Single(calls));
    }

    [Fact]
    public async Task CancellingEnumerationCancelsThePendingRpc()
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stop = new CancellationTokenSource();
        var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = await StartFixtureAsync(async ctx =>
        {
            await ReadAsync(ctx, Wire.StartChatGPTLoginRequest.Parser);
            using var registration = ctx.RequestAborted.Register(() => aborted.TrySetResult());
            await WriteAsync(ctx, new Wire.StartChatGPTLoginEvent { VerificationUrl = Url, UserCode = UserCode });
            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            try { await Task.Delay(Timeout.Infinite, ctx.RequestAborted); }
            catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested) { }
        }, timeout.Token);
        using var session = await AgentSession.AttachAsync(Address(fixture), timeout.Token);
        await using var steps = session.LoginAsync(false, Profile, setActive: false, timeout.Token).GetAsyncEnumerator(stop.Token);
        Assert.True(await steps.MoveNextAsync());
        var pending = steps.MoveNextAsync().AsTask();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await aborted.Task.WaitAsync(timeout.Token);
    }

    [Fact]
    public async Task IsolatedSessionSendsNoLoginCalls()
    {
        using var environment = new AgentSessionTests.CredentialEnvironment("1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token, credentialsDisabled: true);
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);
        await AssertLoginBlockedAsync(session, timeout.Token);
        Assert.Equal(LoopbackAgent.PolicyPath, Assert.Single(agent.Calls));
    }

    private sealed class UnixPinFactAttribute : FactAttribute
    {
        public UnixPinFactAttribute()
        {
            if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux())
                Skip = "Pinned sessions require private Unix token files on macOS or Linux.";
        }
    }

    [UnixPinFact]
    public async Task ViewerSendsNoLoginCallsEvenWithoutIsolation()
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var identity = new Wire.GetDevelopmentHostIdentityResponse
        {
            HostInstance = "fixture-host", Build = "fixture-build", Contract = "fixture-contract", SchemaVersion = 1
        };
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token, viewer: new(identity));
        var root = Directory.CreateTempSubdirectory("cloud-login-fixture-");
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
                Endpoint = agent.Address, TokenFile = tokenFile, Conversation = "fixture-chat", Epoch = "fixture-epoch",
                Identity = new
                {
                    Host = identity.HostInstance, identity.Build, identity.Contract,
                    Schema = identity.SchemaVersion, Store = "fixture-store"
                }
            }), timeout.Token);

            using var session = await AgentSession.AttachPinnedAsync(pinFile, timeout.Token, observe: true);
            var attachCalls = agent.Calls.ToArray();
            Assert.Contains(LoopbackAgent.IdentityPath, attachCalls);
            Assert.DoesNotContain(LoopbackAgent.PolicyPath, attachCalls);
            await AssertLoginBlockedAsync(session, timeout.Token);
            Assert.Equal(attachCalls, agent.Calls.ToArray());
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task AssertLoginBlockedAsync(ICloudLoginSession session, CancellationToken token)
    {
        Assert.False(session.CanLogin);
        foreach (var claude in new[] { false, true })
            await Assert.ThrowsAsync<InvalidOperationException>(() => CollectAsync(session.LoginAsync(claude, Profile, setActive: false, token)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.SubmitCodeAsync(Id, PastedCode, token));
    }

    private static async Task<List<LoginStep>> CollectAsync(IAsyncEnumerable<LoginStep> steps)
    {
        var result = new List<LoginStep>();
        await foreach (var step in steps) result.Add(step);
        return result;
    }

    private static async Task<WebApplication> StartFixtureAsync(RequestDelegate handle, CancellationToken token)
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

    private static async Task WriteAsync(HttpContext ctx, IMessage message)
    {
        var header = new byte[5];
        var payload = message.ToByteArray();
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), payload.Length);
        await ctx.Response.Body.WriteAsync(header, ctx.RequestAborted);
        await ctx.Response.Body.WriteAsync(payload, ctx.RequestAborted);
    }
}
