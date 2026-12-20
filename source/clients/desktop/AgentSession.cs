using System.Net.Sockets;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Grpc.Net.Client;

namespace Cercano.Desktop;

public interface IAgentSession : IDisposable
{
    IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token);
    Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token);
    Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token);
}

public sealed partial class AgentSession : IAgentSession
{
    private readonly GrpcChannel channel;
    private readonly Agent.Agent.AgentClient client;
    private readonly bool isolated;

    private readonly PinnedHost? pin;
    private AsyncServerStreamingCall<Agent.StreamProcessResponse>? attachment;
    public IAsyncStreamReader<Agent.StreamProcessResponse>? Observer => attachment?.ResponseStream;
    private bool viewer;
    internal string NavigationIdentity => pin == null ? "address:" + Address : "store:" + pin.StoreIdentity;
    public bool IsPinned => pin != null;
    public string Address { get; }

    private AgentSession(GrpcChannel channel, bool isolated, string address, PinnedHost? pin)
    {
        this.channel = channel;
        this.isolated = isolated;
        Address = address;
        this.pin = pin;
        client = pin == null ? new(channel) : new(channel.Intercept(headers =>
        {
            foreach (var entry in pin.Headers) headers.Add(entry);
            return headers;
        }));
    }

    public static Task<AgentSession> AttachAsync(string address, CancellationToken token) =>
        ConnectAsync(address, null, token);

    public static async Task<AgentSession> AttachPinnedAsync(string path, CancellationToken token, bool observe = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var host = await Task.Run(() => PinnedHost.Load(path), deadline.Token);
        return await ConnectAsync(host.Address, host, deadline.Token, observe);
    }

    private static async Task<AgentSession> ConnectAsync(string address, PinnedHost? pin, CancellationToken token, bool observe = false, bool requireIsolation = false)
    {
        if (pin == null && Environment.GetEnvironmentVariable("CERCANO_LAUNCHED_DEVELOPMENT") == "1")
            throw new InvalidOperationException("A pinned development host is required.");
        bool isolated = Environment.GetEnvironmentVariable("CERCANO_DISABLE_CREDENTIALS") switch
        {
            null or "0" => false,
            "1" => true,
            _ => throw new InvalidOperationException("Invalid CERCANO_DISABLE_CREDENTIALS setting.")
        };
        isolated |= requireIsolation;
        var split = address.LastIndexOf(':');
        if (split <= 0 || address.Any(char.IsWhiteSpace) || address.IndexOfAny(['/', '\\', '@', '?', '#']) >= 0 ||
            !ushort.TryParse(address.AsSpan(split + 1), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var port) || port == 0 ||
            !Uri.TryCreate("http://" + address, UriKind.Absolute, out var uri) || uri.Port != port)
            throw new ArgumentException("Expected host:port.", nameof(address));

        // Direct h2c, as in DialExisting. Never route agent calls through a system proxy.
        var handler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false,
            ConnectTimeout = TimeSpan.FromMilliseconds(600) };
        if (isolated || pin != null)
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
        }), isolated, address, pin);
        try
        {
            token.ThrowIfCancellationRequested();
            if (isolated)
            {
                using var call = session.client.GetCredentialPolicyAsync(new(), deadline: DateTime.UtcNow.AddMilliseconds(600), cancellationToken: token);
                if (!(await call.ResponseAsync).CredentialsDisabled)
                    throw new InvalidOperationException("Agent credentials are not disabled.");
            }
            if (pin != null)
            {
                if (observe)
                {
                    session.viewer = true;
                    await pin.ValidateAsync(session.client, token);
                    return session;
                }
                // Delivery precedes terminal binding and needs host authentication only.
                var control = new Agent.Agent.AgentClient(session.channel.Intercept(_ => pin.Authentication));
                await pin.DeliverAsync(control, token);
                await pin.ValidateAsync(session.client, token);
                // Keep the observer open through intentional release. The handshake
                // timeout bounds startup only, not the lifetime of the stream.
                session.attachment = session.client.AttachConversation(new() { ConversationId = pin.Conversation });
                var headers = await session.attachment.ResponseHeadersAsync.WaitAsync(token);
                var enrolled = headers.Where(h => h.Key == "cercano-terminal-attached").ToArray();
                if (enrolled.Length != 1 || enrolled[0].Value != "true")
                {
                    // Surface the status for a trailers-only rejection.
                    await session.attachment.ResponseStream.MoveNext(token);
                    throw new InvalidOperationException("Agent did not confirm terminal attachment.");
                }
            }
            return session;
        }
        catch { session.Dispose(); throw; }
    }

    public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) =>
        viewer ? throw new InvalidOperationException() : HistoryReader.ReadAsync(client, id, token);

    public async Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException();
        using var call = client.ListConversationsAsync(new(), deadline: DateTime.UtcNow.AddSeconds(15), cancellationToken: token);
        return (await call.ResponseAsync).Conversations.Select(c => new ChatSummary(c.Id, c.Title, c.ProjectDir, c.Recap)).ToArray();
    }

    public async Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token)
    {
        if (viewer || isolated) throw new InvalidOperationException("Credentials are disabled.");
        try
        {
            using var call = client.SetCloudProfileKeyAsync(new() { Name = name, ApiKey = key },
                deadline: DateTime.UtcNow.AddSeconds(30), cancellationToken: token);
            if (!(await call.ResponseAsync).Ok) throw new InvalidOperationException("Agent rejected the profile key.");
        }
        catch (RpcException) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        catch (RpcException) { throw new InvalidOperationException("Could not confirm the profile key update."); }
    }

    // Only deliberate window closure releases ownership. Dispose is transport-only.
    public Task ReleaseAsync(CancellationToken token) => viewer ? Task.CompletedTask : pin?.ReleaseAsync(client, token) ?? Task.CompletedTask;

    public void Dispose()
    {
        attachment?.Dispose();
        channel.Dispose();
    }
}
