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
    private sealed class Transport(GrpcChannel channel, Metadata? metadata) : IDisposable
    {
        public GrpcChannel Channel { get; } = channel;
        public Agent.Agent.AgentClient Client { get; } = metadata == null ? new(channel) : new(channel.Intercept(headers =>
        {
            foreach (var entry in metadata) headers.Add(entry);
            return headers;
        }));
        public AsyncServerStreamingCall<Agent.StreamProcessResponse>? Attachment { get; set; }

        public void Dispose()
        {
            try { Attachment?.Dispose(); }
            finally { Channel.Dispose(); }
        }
    }

    // The transport reference is also the generation fence for failed sends.
    private volatile Transport? transport;
    private readonly SemaphoreSlim transportGate = new(1, 1);
    private readonly CancellationTokenSource closing = new();
    private readonly CancellationToken closingToken;
    private int disposeStarted;
    private bool releaseStarted; // guarded by transportGate
    private readonly bool isolated;
    private readonly PinnedHost? pin;
    private readonly bool viewer;

    private Transport CurrentTransport => transport ?? throw (Volatile.Read(ref disposeStarted) != 0
        ? new ObjectDisposedException(nameof(AgentSession))
        : new InvalidOperationException("No validated agent transport; explicitly reopen the pinned session."));
    private Agent.Agent.AgentClient client => CurrentTransport.Client;
    public IAsyncStreamReader<Agent.StreamProcessResponse>? Observer => transport?.Attachment?.ResponseStream;
    internal string NavigationIdentity => pin == null ? "address:" + Address : "store:" + pin.StoreIdentity;
    public bool IsPinned => pin != null;
    public string Address { get; }

    private AgentSession(Transport transport, bool isolated, string address, PinnedHost? pin, bool viewer)
    {
        this.transport = transport;
        this.isolated = isolated;
        Address = address;
        this.pin = pin;
        this.viewer = viewer;
        closingToken = closing.Token;
        if (transport.Attachment != null) _ = MonitorAttachmentAsync(transport);
    }

    public static Task<AgentSession> AttachAsync(string address, CancellationToken token) =>
        ConnectAsync(address, null, token);

    public static async Task<AgentSession> AttachPinnedAsync(string path, CancellationToken token, bool observe = false, bool installed = false, Func<string, Task<bool>>? takeover = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var host = await Task.Run(() => PinnedHost.Load(path, installed), deadline.Token);
        try { return await ConnectAsync(host.Address, host, deadline.Token, observe, offerTakeover: takeover != null); }
        catch (AttachmentConflict conflict) when (takeover != null)
        {
            await conflict.ConfirmAsync(takeover, token);
            return await conflict.AttachAsync(token);
        }
    }

    // The latest published target: acquire a fresh conversation while accepting
    // launch delivery on a short-lived control transport, then attach like any
    // pinned session. Mirrors the terminal's new-selection flow.
    public static async Task<AgentSession> AttachLatestAsync(CancellationToken token, Func<string, Task<bool>>? takeover = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var pending = await Task.Run(PinnedHost.FromLatest, deadline.Token);
        PinnedHost acquired;
        var isolated = IsolationRequested();
        using (var control = CreateTransport(pending.Address, pending.Authentication, isolated))
        {
            await CheckCredentialIsolationAsync(control, isolated, deadline.Token);
            acquired = await pending.AcquireFreshAsync(control.Client, deadline.Token);
        }
        try { return await ConnectAsync(acquired.Address, acquired, deadline.Token, requireIsolation: isolated, offerTakeover: takeover != null); }
        catch (AttachmentConflict conflict) when (takeover != null)
        {
            await conflict.ConfirmAsync(takeover, token);
            return await conflict.AttachAsync(token);
        }
    }

    private static async Task<AgentSession> ConnectAsync(string address, PinnedHost? pin, CancellationToken token, bool observe = false, bool requireIsolation = false, bool offerTakeover = false, string? expectedTerminal = null)
    {
        if (pin == null && Environment.GetEnvironmentVariable("CERCANO_LAUNCHED_DEVELOPMENT") == "1")
            throw new InvalidOperationException("A pinned development host is required.");
        bool isolated = IsolationRequested() || requireIsolation;
        var transport = CreateTransport(address, pin?.Headers, isolated);
        try
        {
            token.ThrowIfCancellationRequested();
            await CheckCredentialIsolationAsync(transport, isolated, token);
            if (pin != null)
            {
                if (!observe)
                {
                    // Delivery precedes terminal binding and needs host authentication only.
                    var control = new Agent.Agent.AgentClient(transport.Channel.Intercept(_ => pin.Authentication));
                    await pin.DeliverAsync(control, token);
                }
                await pin.ValidateAsync(transport.Client, token);
                if (!observe)
                {
                    try { await AttachTerminalAsync(transport, pin, token, expectedTerminal); }
                    catch (RpcException error) when (offerTakeover && TakeoverTarget(error) is string target)
                    {
                        throw new AttachmentConflict(pin, isolated, target);
                    }
                }
            }
            return new AgentSession(transport, isolated, address, pin, observe && pin != null);
        }
        catch { transport.Dispose(); throw; }
    }

    private static bool IsolationRequested() => Environment.GetEnvironmentVariable("CERCANO_DISABLE_CREDENTIALS") switch
        {
            null or "0" => false,
            "1" => true,
            _ => throw new InvalidOperationException("Invalid CERCANO_DISABLE_CREDENTIALS setting.")
        };

    private static Transport CreateTransport(string address, Metadata? headers, bool isolated)
    {
        var split = address.LastIndexOf(':');
        if (split <= 0 || address.Any(char.IsWhiteSpace) || address.IndexOfAny(['/', '\\', '@', '?', '#']) >= 0 ||
            !ushort.TryParse(address.AsSpan(split + 1), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var port) || port == 0 ||
            !Uri.TryCreate("http://" + address, UriKind.Absolute, out var uri) || uri.Port != port)
            throw new ArgumentException("Expected host:port.", nameof(address));

        // Direct h2c, as in DialExisting. Never route agent calls through a system proxy.
        var handler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false,
            ConnectTimeout = TimeSpan.FromMilliseconds(600) };
        if (isolated || headers != null)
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
        try
        {
            return new Transport(GrpcChannel.ForAddress(uri, new GrpcChannelOptions
            {
                HttpHandler = handler, DisposeHttpClient = true,
                MaxSendMessageSize = 64 << 20, MaxReceiveMessageSize = 64 << 20
            }), headers);
        }
        catch { handler.Dispose(); throw; }
    }

    private static async Task CheckCredentialIsolationAsync(Transport transport, bool isolated, CancellationToken token)
    {
        if (!isolated) return;
        using var call = transport.Client.GetCredentialPolicyAsync(new(), deadline: DateTime.UtcNow.AddMilliseconds(600), cancellationToken: token);
        if (!(await call.ResponseAsync.ConfigureAwait(false)).CredentialsDisabled)
            throw new InvalidOperationException("Agent credentials are not disabled.");
    }

    private static async Task AttachTerminalAsync(Transport transport, PinnedHost pin, CancellationToken token, string? expectedTerminal = null)
    {
        // Keep the observer open through intentional release. The handshake
        // timeout bounds startup only, not the lifetime of the stream.
        token.ThrowIfCancellationRequested();
        var headersOnce = expectedTerminal == null ? null : new Metadata { { "cercano-takeover-terminal", expectedTerminal } };
        // The owner must observe input requests: ask_user questions travel on
        // this attachment stream as InputRequestState frames (snapshot before
        // replay, live changes after); the turn stream never carries them.
        var attachment = transport.Client.AttachConversation(new() { ConversationId = pin.Conversation, ObserveInputRequests = true }, headersOnce);
        transport.Attachment = attachment;
        var headers = await attachment.ResponseHeadersAsync.WaitAsync(token).ConfigureAwait(false);
        var enrolled = headers.Where(h => h.Key == "cercano-terminal-attached").ToArray();
        if (enrolled.Length != 1 || enrolled[0].Value != "true")
        {
            // Surface the status for a trailers-only rejection.
            await attachment.ResponseStream.MoveNext(token).ConfigureAwait(false);
            throw new InvalidOperationException("Agent did not confirm terminal attachment.");
        }
    }

    public IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, CancellationToken token) =>
        viewer ? throw new InvalidOperationException() : HistoryReader.ReadAsync(client, id, token);

    public async Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException();
        using var call = client.ListConversationsAsync(new(), deadline: DateTime.UtcNow.AddSeconds(15), cancellationToken: token);
        return (await call.ResponseAsync).Conversations.Select(c =>
            new ChatSummary(c.Id, c.Title, c.ProjectDir, c.Recap, ChatActivity.FromWire(c.LastTurnAt), c.Archived, c.AutonomyPaused, NormalizeProfile(c.SessionProfile))).ToArray();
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

    private async Task RecoverSendTransportAsync(Transport failed, PinnedHost ownerPin, RpcException interruption,
        CancellationToken token)
    {
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
            budget.CancelAfter(TimeSpan.FromSeconds(3));
            var recoveryToken = budget.Token;
            // Dispose may synchronously wait for the gate on the UI thread. Never
            // invoke the pin's async methods on that synchronization context here.
            await transportGate.WaitAsync(recoveryToken).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            try
            {
                if (releaseStarted || !ReferenceEquals(transport, failed)) return;
                recoveryToken.ThrowIfCancellationRequested();
                transport = null;
                failed.Dispose();

                const int maxAttempts = 3;
                for (int attempt = 1; ; attempt++)
                {
                    recoveryToken.ThrowIfCancellationRequested();
                    Transport? replacement = CreateTransport(Address, ownerPin.Headers, isolated);
                    try
                    {
                        await CheckCredentialIsolationAsync(replacement, isolated, recoveryToken).ConfigureAwait(false);
                        await ownerPin.ValidateAsync(replacement.Client, recoveryToken).ConfigureAwait(false);
                        await AttachTerminalAsync(replacement, ownerPin, recoveryToken).ConfigureAwait(false);
                        recoveryToken.ThrowIfCancellationRequested();
                        transport = replacement;
                        _ = MonitorAttachmentAsync(replacement);
                        replacement = null; // Ownership transferred to this session.
                        return;
                    }
                    catch (RpcException error) when (error.StatusCode == StatusCode.Unavailable && attempt < maxAttempts)
                    {
                        // Only transient transport failures are retried, on a fresh channel.
                    }
                    finally { replacement?.Dispose(); }
                    await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), recoveryToken).ConfigureAwait(false);
                }
            }
            finally { transportGate.Release(); }
        }
        catch (Exception error)
        {
            // The caller must receive the original interruption, even if recovery
            // fails. Its request may already have reached the host.
            interruption.Data["TransportRecoveryFailure"] = error;
        }
    }

    /// <summary>Acquires a new conversation on this pinned owner session's host without replacing this session.</summary>
    public async Task<AgentSession> AcquireFreshAsync(CancellationToken token)
    {
        if (viewer || pin == null) throw new InvalidOperationException("Fresh acquisition requires a pinned owner session.");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        budget.CancelAfter(TimeSpan.FromSeconds(15));
        // Dispose may synchronously wait for the gate on the UI thread.
        await transportGate.WaitAsync(budget.Token).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            if (releaseStarted) throw new InvalidOperationException("Session release has already started.");
            var control = new Agent.Agent.AgentClient(CurrentTransport.Channel.Intercept(_ => pin.Authentication));
            var fresh = await pin.AcquireFreshAsync(control, budget.Token).ConfigureAwait(false);
            return await ConnectAsync(fresh.Address, fresh, budget.Token, requireIsolation: isolated).ConfigureAwait(false);
        }
        finally { transportGate.Release(); }
    }

    // Only deliberate window closure releases ownership. Dispose is transport-only.
    public async Task ReleaseAsync(CancellationToken token)
    {
        if (viewer || pin == null || closingToken.IsCancellationRequested) return;
        using var release = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        await transportGate.WaitAsync(release.Token).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            var current = CurrentTransport;
            release.Token.ThrowIfCancellationRequested();
            releaseStarted = true;
            await pin.ReleaseAsync(current.Client, release.Token).ConfigureAwait(false);
        }
        finally { transportGate.Release(); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposeStarted, 1) != 0) return;
        closing.Cancel();
        transportGate.Wait();
        try
        {
            var current = transport;
            transport = null;
            current?.Dispose();
        }
        finally
        {
            transportGate.Release();
            closing.Dispose();
        }
    }
}
