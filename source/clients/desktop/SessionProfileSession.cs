using Grpc.Core;
using System.Runtime.CompilerServices;
using Wire = global::Agent;

namespace Cercano.Desktop;

public sealed record SessionProfileState(string Active, IReadOnlyList<string> Available);

public interface ISessionProfileSession
{
    Task<SessionProfileState> ReadProfileAsync(string chat, CancellationToken token);
    Task<bool> SetProfileAsync(string chat, string name, CancellationToken token);
    IAsyncEnumerable<string> ProfileChanges(string chat, CancellationToken token);
}

public sealed partial class AgentSession : ISessionProfileSession
{
    public async Task<SessionProfileState> ReadProfileAsync(string chat, CancellationToken token)
    {
        // Same refusals as IToolDetailSession.ReadToolCallAsync (ToolDetailSession.cs).
        if (viewer || pin != null && pin.Conversation != chat) throw new InvalidOperationException();
        ArgumentException.ThrowIfNullOrWhiteSpace(chat);
        token.ThrowIfCancellationRequested();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var ct = linked.Token;
        try
        {
            // The terminal fetch uses a 2-second timeout (source/clients/cli/internal/ui/model.go:667).
            var response = await client.GetSessionProfileAsync(
                new Wire.GetSessionProfileRequest { ConversationId = chat },
                deadline: DateTime.UtcNow.AddSeconds(2), cancellationToken: ct).ResponseAsync.ConfigureAwait(false);
            // The terminal normalizes "default" to "" (source/clients/cli/internal/ui/model.go:658).
            return new SessionProfileState(NormalizeProfile(response.Active), response.Available);
        }
        catch (RpcException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
    }

    public async Task<bool> SetProfileAsync(string chat, string name, CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException("Read-only viewer.");
        ArgumentException.ThrowIfNullOrWhiteSpace(chat);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        // The pinned-chat refusal comes after the argument validation so a blank chat
        // always surfaces as ArgumentException, never as the pin mismatch message.
        if (pin != null && pin.Conversation != chat) throw new InvalidOperationException("Wrong pinned conversation.");
        token.ThrowIfCancellationRequested();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var ct = linked.Token;
        try
        {
            // The terminal set is fire-and-forget with no timeout (source/clients/cli/internal/ui/model.go:3586),
            // so a 10-second deadline is used here instead.
            var response = await client.SetSessionProfileAsync(
                new Wire.SetSessionProfileRequest { Name = name, ConversationId = chat },
                deadline: DateTime.UtcNow.AddSeconds(10), cancellationToken: ct).ResponseAsync.ConfigureAwait(false);
            return response.Ok;
        }
        catch (RpcException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
    }

    public async IAsyncEnumerable<string> ProfileChanges(string chat, [EnumeratorCancellation] CancellationToken token)
    {
        // Same refusals as IToolDetailSession.ReadToolCallAsync (ToolDetailSession.cs).
        if (viewer || pin != null && pin.Conversation != chat) throw new InvalidOperationException();
        ArgumentException.ThrowIfNullOrWhiteSpace(chat);
        token.ThrowIfCancellationRequested();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var request = linked.Token;
        // Subscribe first (RuntimeFeed.cs pattern); this stream yields no snapshot.
        using var events = client.SubscribeEvents(new Wire.SubscribeEventsRequest(), cancellationToken: request);
        var iterator = events.ResponseStream;
        while (true)
        {
            Wire.SessionProfileChanged change;
            try
            {
                if (!await iterator.MoveNext(request).ConfigureAwait(false)) break;
                var current = iterator.Current;
                if (current.EventCase != Wire.ClientEvent.EventOneofCase.SessionProfileChanged) continue;
                if (current.SessionProfileChanged.ConversationId != chat) continue;
                change = current.SessionProfileChanged;
            }
            catch (RpcException) when (request.IsCancellationRequested)
            {
                throw new OperationCanceledException(request);
            }
            // The terminal normalizes "default" to "" (source/clients/cli/internal/ui/model.go:658).
            yield return NormalizeProfile(change.Profile);
        }
    }

    // Matches the terminal's normalizeProfile (source/clients/cli/internal/ui/model.go:658).
    private static string NormalizeProfile(string profile) => profile == "default" ? "" : profile;
}
