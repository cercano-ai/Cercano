using System.Net.Sockets;
using Grpc.Core;
using Grpc.Net.Client;

namespace Cercano.Desktop;

public interface IAgentSession : IDisposable
{
    Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token);
    Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token);
}

public sealed class AgentSession : IAgentSession
{
    private readonly GrpcChannel channel;
    private readonly Agent.Agent.AgentClient client;
    private readonly bool isolated;

    private AgentSession(GrpcChannel channel, bool isolated)
    {
        this.channel = channel;
        this.isolated = isolated;
        client = new(channel);
    }

    public static async Task<AgentSession> AttachAsync(string address, CancellationToken token)
    {
        if (Environment.GetEnvironmentVariable("CERCANO_LAUNCHED_DEVELOPMENT") == "1")
            throw new InvalidOperationException("A pinned development host is required.");
        bool isolated = Environment.GetEnvironmentVariable("CERCANO_DISABLE_CREDENTIALS") switch
        {
            null or "0" => false,
            "1" => true,
            _ => throw new InvalidOperationException("Invalid CERCANO_DISABLE_CREDENTIALS setting.")
        };
        var split = address.LastIndexOf(':');
        if (split <= 0 || address.Any(char.IsWhiteSpace) || address.IndexOfAny(['/', '\\', '@', '?', '#']) >= 0 ||
            !ushort.TryParse(address.AsSpan(split + 1), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var port) || port == 0 ||
            !Uri.TryCreate("http://" + address, UriKind.Absolute, out var uri) || uri.Port != port)
            throw new ArgumentException("Expected host:port.", nameof(address));

        // Direct h2c, as in DialExisting. Never route agent calls through a system proxy.
        var handler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false,
            ConnectTimeout = TimeSpan.FromMilliseconds(600) };
        if (isolated)
        {
            // A replacement transport needs its own credential-policy check.
            int opened = 0;
            handler.ConnectCallback = async (context, ct) =>
            {
                if (Interlocked.Exchange(ref opened, 1) != 0)
                    throw new IOException("Reconnect to verify credential isolation.");
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(context.DnsEndPoint, ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch { socket.Dispose(); throw; }
            };
        }
        var session = new AgentSession(GrpcChannel.ForAddress(uri, new GrpcChannelOptions
        {
            HttpHandler = handler, DisposeHttpClient = true,
            MaxSendMessageSize = 64 << 20, MaxReceiveMessageSize = 64 << 20
        }), isolated);
        try
        {
            token.ThrowIfCancellationRequested();
            if (isolated)
            {
                using var call = session.client.GetCredentialPolicyAsync(new(), deadline: DateTime.UtcNow.AddMilliseconds(600), cancellationToken: token);
                if (!(await call.ResponseAsync).CredentialsDisabled)
                    throw new InvalidOperationException("Agent credentials are not disabled.");
            }
            return session;
        }
        catch { session.Dispose(); throw; }
    }

    public async Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token)
    {
        using var call = client.ListConversationsAsync(new(), deadline: DateTime.UtcNow.AddSeconds(15), cancellationToken: token);
        return (await call.ResponseAsync).Conversations.Select(c => new ChatSummary(c.Id, c.Title, c.ProjectDir, c.Recap)).ToArray();
    }

    public async Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token)
    {
        if (isolated) throw new InvalidOperationException("Credentials are disabled.");
        try
        {
            using var call = client.SetCloudProfileKeyAsync(new() { Name = name, ApiKey = key },
                deadline: DateTime.UtcNow.AddSeconds(30), cancellationToken: token);
            if (!(await call.ResponseAsync).Ok) throw new InvalidOperationException("Agent rejected the profile key.");
        }
        catch (RpcException) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        catch (RpcException) { throw new InvalidOperationException("Could not confirm the profile key update."); }
    }

    public void Dispose() => channel.Dispose();
}
