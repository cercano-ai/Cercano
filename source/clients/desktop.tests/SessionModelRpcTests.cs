using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

[Collection("Credential environment")]
public sealed class SessionModelRpcTests
{
    [Theory]
    [InlineData("tier", StatusCode.OK)]
    [InlineData("clear", StatusCode.OK)]
    [InlineData("tier", StatusCode.Unimplemented)]
    [InlineData("tier", StatusCode.Unavailable)]
    [InlineData("follow", StatusCode.OK)]
    [InlineData("set", StatusCode.OK)]
    [InlineData("unconfirmed", StatusCode.OK)]
    [InlineData("older", StatusCode.OK)]
    [InlineData("viewer", StatusCode.OK)]
    public async Task UsesOnlyTheAdvertisedOwnedRpc(string action, StatusCode changeStatus)
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var current = action is "follow" or "set" or "unconfirmed";
        var statusJson = current ? """{"effective":{"profile":"local-profile","model":"current"},"override":{"profile":"local-profile","model":"current"},"default":{"profile":"local-profile","provider":"OpenAI","model":"normal"},"configured_tiers":[{"tier":"economy","profile":"local-profile","provider":"OpenAI","model":"small"}],"profiles":[{"name":"local-profile","provider":"openai","provider_label":"OpenAI"}]}""" : """{"effective":{"profile":"local-profile","model":"current"},"override":{"profile":"local-profile","model":"current"},"tiers":[{"tier":"economy","model":"small"}]}""";
        var calls = new ConcurrentQueue<(Wire.SessionModelRequest Request, string Epoch, string Terminal)>();
        var operations = new ConcurrentQueue<string>();
        using var host = new HostBuilder().ConfigureWebHost(web => web
            .UseKestrel(options => options.Listen(IPAddress.Loopback, 0, listener => listener.Protocols = HttpProtocols.Http2))
            .Configure(app => app.Run(async context =>
            {
                var rpc = context.Request.Path.Value!.Split('/')[^1];
                if (rpc is not ("GetCredentialPolicy" or "GetDevelopmentHostIdentity" or "CheckRetainedSession" or "AttachConversation"))
                    operations.Enqueue(rpc);
                var response = context.Response;
                response.ContentType = "application/grpc";
                IMessage? reply = rpc switch
                {
                    "GetCredentialPolicy" => new Wire.GetCredentialPolicyResponse
                    {
                        CredentialsDisabled = Environment.GetEnvironmentVariable("CERCANO_DISABLE_CREDENTIALS") == "1"
                    },
                    "GetDevelopmentHostIdentity" => new Wire.GetDevelopmentHostIdentityResponse
                        { HostInstance = "host", Contract = "contract", SchemaVersion = 1 },
                    "CheckRetainedSession" => new Wire.CheckRetainedSessionResponse { State = Wire.RetainedSessionState.Retained },
                    _ => null
                };
                if (rpc == "AttachConversation")
                {
                    response.Headers["cercano-terminal-attached"] = "true";
                    await context.Request.Body.CopyToAsync(Stream.Null, context.RequestAborted);
                    await response.Body.FlushAsync(context.RequestAborted);
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted); }
                    catch (OperationCanceledException) { }
                    return;
                }
                if (rpc is "SessionModel" or "ChangeOwnedSessionModel")
                {
                    var header = new byte[5];
                    await context.Request.Body.ReadExactlyAsync(header, context.RequestAborted);
                    var bytes = new byte[BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1))];
                    await context.Request.Body.ReadExactlyAsync(bytes, context.RequestAborted);
                    calls.Enqueue((Wire.SessionModelRequest.Parser.ParseFrom(bytes),
                        context.Request.Headers["cercano-ownership-epoch"].ToString(),
                        context.Request.Headers["cercano-terminal-attachment"].ToString()));
                    if (rpc == "ChangeOwnedSessionModel" && changeStatus != StatusCode.OK)
                    {
                        response.Headers["grpc-status"] = ((int)changeStatus).ToString();
                        return;
                    }
                    var json = rpc != "ChangeOwnedSessionModel" ? statusJson : action == "clear"
                        ? """{"override":null}"""
                        : action == "follow" ? """{"override":{"profile":"local-profile","model":"small","tier":"economy"}}"""
                        : action == "set" ? """{"override":{"profile":"local-profile","model":"exact/id"}}"""
                        : """{"effective":{"profile":"local-profile","model":"small"},"override":{"profile":"local-profile","model":"small"}}""";
                    reply = new Wire.SessionModelResponse
                    {
                        SupportsOwnedChange = action != "older", ResultJson = ByteString.CopyFromUtf8(json)
                    };
                }
                if (reply == null) { response.Headers["grpc-status"] = "12"; return; }
                var payload = reply.ToByteArray();
                var frame = new byte[payload.Length + 5];
                BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1), payload.Length);
                payload.CopyTo(frame, 5);
                await response.Body.WriteAsync(frame, context.RequestAborted);
                response.AppendTrailer("grpc-status", "0");
            }))).Build();
        await host.StartAsync(token);
        var root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N")));
        try
        {
            var secret = Path.Combine(root.FullName, "token");
            var pin = Path.Combine(root.FullName, "pin.json");
            await File.WriteAllTextAsync(secret, new string('a', 64), token);
            File.SetUnixFileMode(secret, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            await File.WriteAllTextAsync(pin, JsonSerializer.Serialize(new
            {
                Endpoint = new Uri(host.Services.GetRequiredService<IServer>().Features
                    .Get<IServerAddressesFeature>()!.Addresses.Single()).Authority,
                TokenFile = secret, Conversation = "mine", Epoch = "epoch",
                Identity = new { Host = "host", Build = "build", Contract = "contract", Schema = 1, Store = "store" }
            }), token);
            using var agent = await AgentSession.AttachPinnedAsync(pin, token, observe: action == "viewer");
            ISessionModelSession session = agent;
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.ReadSessionModelAsync("other", "/workspace", token));
            if (action == "viewer")
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => session.ReadSessionModelAsync("mine", "/workspace", token));
                Assert.Empty(operations);
                return;
            }
            var offer = await session.ReadSessionModelAsync("mine", "/workspace", token);
            Assert.Equal("local-profile / current", offer.Status.EffectiveLabel);
            Assert.Equal(current ? "economy — OpenAI / small" : "economy — small", offer.Choices[0].Label);
            // An account the agent did not report cannot be pinned.
            Assert.Throws<InvalidOperationException>(() => { _ = offer.ApplyAsync(SessionModelOffer.Pin("invented", "model"), token); });
            var choice = action == "set" ? SessionModelOffer.Pin("local-profile", "exact/id") : offer.Choices.Single(c => action == "clear" ? c.Tier == null : c.Tier == "economy");
            if (action == "older")
            {
                Assert.False(offer.SupportsOwnedChange);
                Assert.Throws<InvalidOperationException>(() => { _ = offer.ApplyAsync(choice, token); });
            }
            else if (action == "unconfirmed") // The agent saved an exact model, not the tier.
                await Assert.ThrowsAsync<InvalidDataException>(() => offer.ApplyAsync(choice, token));
            else if (changeStatus != StatusCode.OK)
            {
                var error = await Assert.ThrowsAsync<RpcException>(() => offer.ApplyAsync(choice, token));
                Assert.Equal(changeStatus, error.StatusCode);
                Assert.Throws<InvalidOperationException>(() => { _ = offer.ApplyAsync(choice, token); });
            }
            else
            {
                var result = await offer.ApplyAsync(choice, token);
                Assert.Equal(action == "clear" ? null : action == "set" ? "exact/id" : "small", result.Override?.Model);
            }
            Assert.Equal(action == "older" ? ["SessionModel"] : new[] { "SessionModel", "ChangeOwnedSessionModel" }, operations);
            Assert.All(calls, c =>
            {
                Assert.Equal("mine", c.Request.ConversationId);
                Assert.Equal("/workspace", c.Request.WorkDir);
                Assert.Equal("epoch", c.Epoch);
                Assert.False(string.IsNullOrEmpty(c.Terminal));
            });
            var requests = calls.Select(c => c.Request).ToArray();
            Assert.Equal("status", requests[0].Action);
            if (action != "older")
            {
                Assert.Equal(action == "unconfirmed" ? "follow" : action, requests[1].Action);
                Assert.Equal(action is "tier" or "set" ? "local-profile" : "", requests[1].Profile);
                Assert.Equal(action == "clear" ? "" : action == "set" ? "exact/id" : "economy", requests[1].Model);
            }
        }
        finally { root.Delete(recursive: true); }
        await host.StopAsync(token);
    }
}
