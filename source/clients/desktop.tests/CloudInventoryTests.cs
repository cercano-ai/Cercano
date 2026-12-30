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
public sealed class CloudInventoryTests
{
    private const string InventoryPath = "/agent.Agent/GetCloudProfiles";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProjectsOnlyAccountMetadataFromTypedRead(bool empty)
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var reply = new Wire.GetCloudProfilesResponse();
        if (!empty)
        {
            reply.Active = "work";
            reply.Profiles.Add(new Wire.CloudProfileInfo
            {
                Name = "work", Provider = "anthropic", Flavor = "messages", HasKey = true,
                BaseUrl = "https://fixture.example.invalid", AccountEmail = "me@example.invalid", AwsProfile = "fixture-aws",
                ProfileLabel = "Client A", ModelChoices = new() { TierOverrides = { { "premium", "large" } } },
                RecommendedQualityModels = { { "premium", "medium" }, { "economy", "small" } }
            });
            reply.Profiles.Add(new Wire.CloudProfileInfo { Name = "Work", Provider = "openai", Flavor = "responses" });
        }
        var calls = new ConcurrentQueue<string>();
        await using var fixture = await StartFixtureAsync(calls, async ctx =>
        {
            var payload = reply.ToByteArray();
            var header = new byte[5];
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), payload.Length);
            await ctx.Response.Body.WriteAsync(header, ctx.RequestAborted);
            await ctx.Response.Body.WriteAsync(payload, ctx.RequestAborted);
            ctx.Response.AppendTrailer("grpc-status", "0");
        }, timeout.Token);
        using var session = await AgentSession.AttachAsync(Address(fixture), timeout.Token);
        ICloudInventory inventory = session;

        CloudAccount[] expected = empty ? [] : [
            new("work", "anthropic", true, true, "Client A", new(new("large", "medium"), new("", ""), new("", "small"))),
            new("Work", "openai", false, false, "", new(new("", ""), new("", ""), new("", "")))];
        Assert.Equal(expected, await inventory.AccountsAsync(timeout.Token));
        Assert.Equal(InventoryPath, Assert.Single(calls));
        Assert.Equal(new[] { "AcceptsKey", "Active", "DisplayName", "Label", "Name", "Provider", "Quality" },
            typeof(CloudAccount).GetProperties().Select(p => p.Name).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelsPendingReadOnCallerCancellationOrSessionClose(bool close)
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var caller = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = await StartFixtureAsync(new(), async ctx =>
        {
            using var registration = ctx.RequestAborted.Register(() => aborted.TrySetResult());
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ctx.RequestAborted); }
            catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested) { }
        }, timeout.Token);
        using var session = await AgentSession.AttachAsync(Address(fixture), timeout.Token);
        var pending = session.AccountsAsync(caller.Token);
        await started.Task.WaitAsync(timeout.Token);
        if (close) session.Dispose();
        else caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(timeout.Token));
        Assert.True(pending.IsCanceled);
        await aborted.Task.WaitAsync(timeout.Token);
    }

    [Fact]
    public async Task DoesNotExposeRpcFailureDetails()
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var fixture = await StartFixtureAsync(new(), ctx =>
        {
            ctx.Response.Headers["grpc-status"] = "13";
            ctx.Response.Headers["grpc-message"] = "fixture-private-detail";
            return Task.CompletedTask;
        }, timeout.Token);
        using var session = await AgentSession.AttachAsync(Address(fixture), timeout.Token);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => session.AccountsAsync(timeout.Token));
        Assert.Equal("Could not load cloud accounts.", error.Message);
        Assert.Null(error.InnerException);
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
    public async Task RefusesViewerWithoutSendingAnInventoryCall()
    {
        using var environment = new AgentSessionTests.CredentialEnvironment(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var identity = new Wire.GetDevelopmentHostIdentityResponse
        {
            HostInstance = "fixture-host", Build = "fixture-build", Contract = "fixture-contract", SchemaVersion = 1
        };
        await using var agent = await LoopbackAgent.StartAsync(timeout.Token, viewer: new(identity));
        var root = Directory.CreateTempSubdirectory("cloud-inventory-fixture-");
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
            Assert.Contains(LoopbackAgent.IdentityPath, attachCalls);
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.AccountsAsync(timeout.Token));
            Assert.Equal(attachCalls, agent.Calls.ToArray());
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task<WebApplication> StartFixtureAsync(ConcurrentQueue<string> calls,
        RequestDelegate handleInventory, CancellationToken token)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0, listener => listener.Protocols = HttpProtocols.Http2));
        var app = builder.Build();
        app.Run(async ctx =>
        {
            ctx.Response.ContentType = "application/grpc";
            calls.Enqueue(ctx.Request.Path.Value!);
            if (ctx.Request.Path != InventoryPath)
            {
                ctx.Response.Headers["grpc-status"] = "12";
                return;
            }
            using var body = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(body, ctx.RequestAborted);
            var frame = body.ToArray();
            Assert.Equal(new byte[5], frame[..5]);
            Assert.Equal(new Wire.GetCloudProfilesRequest(), Wire.GetCloudProfilesRequest.Parser.ParseFrom(frame[5..]));
            await handleInventory(ctx);
        });
        try { await app.StartAsync(token); return app; }
        catch { await app.DisposeAsync(); throw; }
    }

    private static string Address(WebApplication app) => new Uri(app.Services.GetRequiredService<IServer>()
        .Features.Get<IServerAddressesFeature>()!.Addresses.Single()).Authority;
}
