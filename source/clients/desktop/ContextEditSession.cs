using Grpc.Core;
using Wire = global::Agent;

namespace Cercano.Desktop;

public interface IContextEditSession
{
    Task<Agent.ProposeContextEditResponse> ProposeAsync(string chat, string instruction, CancellationToken token);
    Task<int> RemoveTurnsAsync(string chat, IReadOnlyList<string> ids, CancellationToken token);
}

public sealed partial class AgentSession : IContextEditSession
{
    public async Task<Agent.ProposeContextEditResponse> ProposeAsync(string chat, string instruction, CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException("Read-only viewer.");
        if (pin != null && pin.Conversation != chat) throw new InvalidOperationException("Wrong pinned conversation.");
        ArgumentException.ThrowIfNullOrWhiteSpace(chat);
        ArgumentException.ThrowIfNullOrWhiteSpace(instruction);
        token.ThrowIfCancellationRequested();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var ct = request.Token;
        ct.ThrowIfCancellationRequested();
        try
        {
            using var call = client.ProposeContextEditAsync(new Wire.ProposeContextEditRequest
            {
                ConversationId = chat, Instruction = instruction.Trim()
            }, deadline: DateTime.UtcNow.AddSeconds(30), cancellationToken: ct);
            return await call.ResponseAsync.ConfigureAwait(false);
        }
        catch (RpcException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        // One call only. Never retry a proposal whose outcome is unknown and
        // never expose agent-supplied status details.
    }

    public async Task<int> RemoveTurnsAsync(string chat, IReadOnlyList<string> ids, CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException("Read-only viewer.");
        if (pin != null && pin.Conversation != chat) throw new InvalidOperationException("Wrong pinned conversation.");
        ArgumentException.ThrowIfNullOrWhiteSpace(chat);
        ArgumentNullException.ThrowIfNull(ids);
        // Refuse malformed or duplicated ids before any RPC can observe them.
        var unique = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < ids.Count; index++)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(ids[index]);
            if (!unique.Add(ids[index]))
                throw new ArgumentException($"Duplicate turn id at index {index}.", nameof(ids));
        }
        if (ids.Count == 0) return 0;
        token.ThrowIfCancellationRequested();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var ct = request.Token;
        ct.ThrowIfCancellationRequested();
        var wire = new Wire.DeleteConversationTurnsRequest { ConversationId = chat };
        wire.TurnId.AddRange(ids);
        try
        {
            using var call = client.DeleteConversationTurnsAsync(wire,
                deadline: DateTime.UtcNow.AddSeconds(10), cancellationToken: ct);
            return (await call.ResponseAsync.ConfigureAwait(false)).Deleted;
        }
        catch (RpcException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        // One call only; deletion may already be partially applied server-side.
    }
}
