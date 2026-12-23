using Grpc.Core;
using Wire = global::Agent;

namespace Cercano.Desktop;

public interface IRolloverSession
{
    /// New conversation ID, or null when the agent answers ok=false or an empty ID.
    Task<string?> AcceptRolloverAsync(string offerId, string chat, CancellationToken token);
    Task<bool> DeclineRolloverAsync(string offerId, string chat, CancellationToken token);
}

public sealed partial class AgentSession : IRolloverSession
{
    public async Task<string?> AcceptRolloverAsync(string offerId, string chat, CancellationToken token)
    {
        RefuseRollover(chat);
        ArgumentException.ThrowIfNullOrWhiteSpace(offerId);
        token.ThrowIfCancellationRequested();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var ct = linked.Token;
        try
        {
            // The terminal accept uses a 5-second timeout (source/clients/cli/internal/ui/model.go:4481).
            // One request only: an accept whose outcome is unknown must never be retried.
            var response = await client.AcceptRolloverAsync(
                new Wire.AcceptRolloverRequest { OfferId = offerId, ConversationId = chat },
                deadline: DateTime.UtcNow.AddSeconds(5), cancellationToken: ct).ResponseAsync.ConfigureAwait(false);
            return response.Ok && response.NewConversationId.Length > 0 ? response.NewConversationId : null;
        }
        catch (RpcException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
    }

    public async Task<bool> DeclineRolloverAsync(string offerId, string chat, CancellationToken token)
    {
        RefuseRollover(chat);
        ArgumentException.ThrowIfNullOrWhiteSpace(offerId);
        token.ThrowIfCancellationRequested();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var ct = linked.Token;
        try
        {
            // The terminal decline is fire-and-forget in the background with no timeout
            // (source/clients/cli/internal/ui/model.go:4496); the 5-second deadline here keeps
            // the desktop call bounded like the accept. One request, never retried.
            var response = await client.DeclineRolloverAsync(
                new Wire.DeclineRolloverRequest { OfferId = offerId, ConversationId = chat },
                deadline: DateTime.UtcNow.AddSeconds(5), cancellationToken: ct).ResponseAsync.ConfigureAwait(false);
            return response.Ok;
        }
        catch (RpcException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
    }

    private void RefuseRollover(string chat)
    {
        if (viewer) throw new InvalidOperationException("Read-only viewer.");
        ArgumentException.ThrowIfNullOrWhiteSpace(chat);
        // The pinned-chat refusal comes after the argument validation so a blank chat
        // always surfaces as ArgumentException, never as the pin mismatch message.
        if (pin != null && pin.Conversation != chat) throw new InvalidOperationException("Wrong pinned conversation.");
    }
}
