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
public sealed class CloudRemovalTests
{
    private const string RemovePath = "/agent.Agent/RemoveCloudProfile";
    private const string Profile = "MiXeD Case Profile";
    private const string PrivateDetail = "fixture-private-detail";

    [Theory]
    [InlineData(true, "", "0", true)]
    [InlineData(false, PrivateDetail, "0", false)]
    [InlineData(true, PrivateDetail, "0", false)]
    [InlineData(true, "", "14", false)]
    [InlineData(null, "", "0", false)]
    public async Task OnlyConfirmsAnUnambiguousSuccess(bool? ok, string error, string status, bool expected)
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var requests = new ConcurrentQueue<Wire.RemoveCloudProfileRequest>();
        await using var app = await StartFixtureAsync(requests, async ctx =>
        {
            if (ok is bool value)
            {
                var payload = new Wire.RemoveCloudProfileResponse { Ok = value, Error = error }.ToByteArray();
                var header = new byte[5];
                BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), payload.Length);
                await ctx.Response.Body.WriteAsync(header, ctx.RequestAborted);
                await ctx.Response.Body.WriteAsync(payload, ctx.RequestAborted);
            }
            else
            {
                // OK without a unary response body is not a confirmation.
                ctx.Response.Headers["grpc-status"] = status;
                return;
            }
            ctx.Response.AppendTrailer("grpc-status", status);
            if (status != "0") ctx.Response.AppendTrailer("grpc-message", PrivateDetail);
        }, timeout.Token);
        using var session = await AttachAsync(app, timeout.Token);
        ICloudRemoval removal = session;

        Assert.Equal(expected, await removal.RemoveAccountAsync(Profile, timeout.Token));
        Assert.Equal(new Wire.RemoveCloudProfileRequest { Name = Profile }, Assert.Single(requests));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingCallReturnsFalseOnCancellationOrDeadlineWithoutRetry(bool letDeadlineExpire)
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var caller = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new ConcurrentQueue<Wire.RemoveCloudProfileRequest>();
        await using var app = await StartFixtureAsync(requests, async ctx =>
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ctx.RequestAborted); }
            catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested) { }
        }, timeout.Token);
        using var session = await AttachAsync(app, timeout.Token);

        var pending = session.RemoveAccountAsync(Profile, caller.Token);
        await started.Task.WaitAsync(timeout.Token);
        if (!letDeadlineExpire) caller.Cancel();
        Assert.False(await pending.WaitAsync(timeout.Token));
        Assert.Equal(Profile, Assert.Single(requests).Name);
    }

    [Fact]
    public async Task RejectsEmptyNamesWithoutSendingAnRpc()
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token);
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);

        foreach (var name in new[] { "", " \t" })
            await Assert.ThrowsAsync<ArgumentException>(() => session.RemoveAccountAsync(name, timeout.Token));
        Assert.Empty(agent.Calls);
    }

    [Fact]
    public async Task RejectsIsolatedSessionsWithoutSendingARemovalRpc()
    {
        using var environment = new AgentSessionTests.CredentialEnvironment("1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token, credentialsDisabled: true);
        using var session = await AgentSession.AttachAsync(agent.Address, timeout.Token);

        await Assert.ThrowsAsync<InvalidOperationException>(() => session.RemoveAccountAsync(Profile, timeout.Token));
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
    public async Task RejectsViewersWithoutSendingARemovalRpc()
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var identity = new Wire.GetDevelopmentHostIdentityResponse
        {
            HostInstance = "fixture-host", Build = "fixture-build", Contract = "fixture-contract", SchemaVersion = 1
        };
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token, viewer: new(identity));
        var root = Directory.CreateTempSubdirectory("cloud-removal-fixture-");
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
                Identity = new { Host = identity.HostInstance, identity.Build, identity.Contract, Schema = identity.SchemaVersion, Store = "fixture-store" }
            }), timeout.Token);

            using var session = await AgentSession.AttachPinnedAsync(pinFile, timeout.Token, observe: true);
            var attachCalls = agent.Calls.ToArray();
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.RemoveAccountAsync(Profile, timeout.Token));
            Assert.Equal(attachCalls, agent.Calls.ToArray());
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task<WebApplication> StartFixtureAsync(ConcurrentQueue<Wire.RemoveCloudProfileRequest> requests,
        RequestDelegate handleRemoval, CancellationToken token)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0, listener => listener.Protocols = HttpProtocols.Http2));
        var app = builder.Build();
        app.Run(async ctx =>
        {
            ctx.Response.ContentType = "application/grpc";
            if (ctx.Request.Path != RemovePath)
            {
                ctx.Response.Headers["grpc-status"] = "12";
                return;
            }
            using var body = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(body, ctx.RequestAborted);
            var frame = body.ToArray();
            Assert.True(frame.Length >= 5);
            Assert.Equal(0, frame[0]);
            Assert.Equal(frame.Length - 5, BinaryPrimitives.ReadInt32BigEndian(frame.AsSpan(1, 4)));
            requests.Enqueue(Wire.RemoveCloudProfileRequest.Parser.ParseFrom(frame[5..]));
            await handleRemoval(ctx);
        });
        try { await app.StartAsync(token); return app; }
        catch { await app.DisposeAsync(); throw; }
    }

    private static Task<AgentSession> AttachAsync(WebApplication app, CancellationToken token) =>
        AgentSession.AttachAsync(new Uri(app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single()).Authority, token);
}
