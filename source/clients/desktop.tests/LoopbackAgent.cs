using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using static Microsoft.AspNetCore.Http.StatusCodes;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

internal sealed class LoopbackAgent : IAsyncDisposable
{
    internal const string ListPath = "/agent.Agent/ListConversations";
    internal const string SetKeyPath = "/agent.Agent/SetCloudProfileKey";
    internal const string PolicyPath = "/agent.Agent/GetCredentialPolicy";

    private readonly IHost host;

    internal string Address { get; private set; } = "";
    internal ConcurrentQueue<string> Calls { get; } = new();
    internal ConcurrentQueue<Wire.SetCloudProfileKeyRequest> KeyRequests { get; } = new();

    // null emulates an older agent that does not implement the policy RPC.
    private LoopbackAgent(bool? credentialsDisabled, Wire.SetCloudProfileKeyResponse keyReply)
    {
        host = new HostBuilder().ConfigureWebHost(web => web
            .UseKestrel(options => options.Listen(IPAddress.Loopback, 0,
                listener => listener.Protocols = HttpProtocols.Http2))
            .Configure(app => app.Run(context => HandleAsync(context, credentialsDisabled, keyReply))))
            .Build();
    }

    internal static async Task<LoopbackAgent> StartAsync(CancellationToken token,
        bool? credentialsDisabled = false, Wire.SetCloudProfileKeyResponse? keyReply = null)
    {
        var agent = new LoopbackAgent(credentialsDisabled,
            keyReply ?? new Wire.SetCloudProfileKeyResponse { Ok = true });
        try
        {
            await agent.host.StartAsync(token);
            var addresses = agent.host.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!;
            agent.Address = new Uri(addresses.Addresses.Single()).Authority;
            return agent;
        }
        catch
        {
            await agent.DisposeAsync();
            throw;
        }
    }

    private async Task HandleAsync(HttpContext context, bool? credentialsDisabled,
        Wire.SetCloudProfileKeyResponse keyReply)
    {
        var request = context.Request;
        var response = context.Response;
        if (request.Protocol != "HTTP/2" || !HttpMethods.IsPost(request.Method) ||
            request.ContentType?.StartsWith("application/grpc", StringComparison.OrdinalIgnoreCase) != true)
        {
            response.StatusCode = Status415UnsupportedMediaType;
            return;
        }

        var path = request.Path.Value ?? "";
        Calls.Enqueue(path);
        IMessage reply;
        switch (path)
        {
            case ListPath:
                await ReadUnaryAsync(request, Wire.ListConversationsRequest.Parser, context.RequestAborted);
                reply = new Wire.ListConversationsResponse
                {
                    Conversations =
                    {
                        new Wire.Conversation
                        {
                            Id = "fixture-chat", Title = "Loopback chat", ProjectDir = "/fixture/project",
                            Recap = "Fixture recap"
                        }
                    }
                };
                break;
            case SetKeyPath:
                KeyRequests.Enqueue(await ReadUnaryAsync(request, Wire.SetCloudProfileKeyRequest.Parser,
                    context.RequestAborted));
                reply = keyReply;
                break;
            case PolicyPath when credentialsDisabled is bool disabled:
                await ReadUnaryAsync(request, Wire.GetCredentialPolicyRequest.Parser, context.RequestAborted);
                reply = new Wire.GetCredentialPolicyResponse { CredentialsDisabled = disabled };
                break;
            default:
                response.ContentType = "application/grpc";
                response.Headers["grpc-status"] = "12"; // Trailers-only UNIMPLEMENTED.
                return;
        }

        response.ContentType = "application/grpc";
        var payload = reply.ToByteArray();
        var header = new byte[5]; // Uncompressed flag followed by big-endian message length.
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), payload.Length);
        await response.Body.WriteAsync(header, context.RequestAborted);
        await response.Body.WriteAsync(payload, context.RequestAborted);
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

    public async ValueTask DisposeAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await host.StopAsync(timeout.Token);
        }
        finally
        {
            if (host is IAsyncDisposable asyncHost)
                await asyncHost.DisposeAsync();
            else
                host.Dispose();
        }
    }
}
