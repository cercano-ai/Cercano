using Grpc.Core;
using Wire = global::Agent;

namespace Cercano.Desktop;

/// <summary>Terminal parity for persisted sub-agent tab visibility
/// (source/clients/cli/internal/ui/tab_visibility.go): dismissed tabs stay
/// hidden across restarts and clients.</summary>
public interface ISubagentVisibilitySession
{
    /// <summary>The persisted sub-agent identities for the parent conversation,
    /// in spawn order. Dismissed children and terminal suites are filtered out
    /// server-side. Throws when the list cannot be read, so an unreadable list is
    /// never mistaken for "no children" (tab_visibility.go reconcile).</summary>
    Task<IReadOnlyList<Agent.SubAgentConversation>> ListAsync(string parent, CancellationToken token);

    /// <summary>Marks the child conversation so a resumed client does not reopen
    /// its tab; true only when the write is confirmed, false when the outcome is
    /// uncertain. Throws <see cref="SubagentVisibilityRejectedException"/> when the
    /// agent definitively rejected the write.</summary>
    Task<bool> DismissAsync(string conversation, CancellationToken token);

    /// <summary>Undoes a dismissal (explicit history open); same outcomes as
    /// <see cref="DismissAsync"/>.</summary>
    Task<bool> ReopenAsync(string conversation, CancellationToken token);
}

/// <summary>The agent definitively refused a visibility write, so nothing was
/// saved (tab_visibility.go: "rejected (visibility unchanged locally)"). Carries
/// no agent error text.</summary>
public sealed class SubagentVisibilityRejectedException() : Exception("Visibility change rejected.");

public sealed partial class AgentSession : ISubagentVisibilitySession
{
    public async Task<IReadOnlyList<Agent.SubAgentConversation>> ListAsync(string parent, CancellationToken token)
    {
        RefuseSubagentVisibility(parent, nameof(parent), parentScoped: true);
        token.ThrowIfCancellationRequested();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var ct = linked.Token;
        try
        {
            // One bounded read, never retried.
            var response = await client.ListSubAgentsAsync(new Wire.ListSubAgentsRequest { ParentId = parent },
                deadline: DateTime.UtcNow.AddSeconds(15), cancellationToken: ct).ResponseAsync.ConfigureAwait(false);
            return response.Subagents.ToArray();
        }
        catch (RpcException) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        catch (RpcException) { throw new IOException("Sub-agent list unavailable."); } // No agent error text surfaces.
    }

    public async Task<bool> DismissAsync(string conversation, CancellationToken token)
    {
        RefuseSubagentVisibility(conversation, nameof(conversation), parentScoped: false);
        token.ThrowIfCancellationRequested();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var ct = linked.Token;
        try
        {
            // Best-effort per the service: an empty reply confirms the write.
            await client.DismissSubAgentAsync(new Wire.DismissSubAgentRequest { ConversationId = conversation },
                deadline: DateTime.UtcNow.AddSeconds(10), cancellationToken: ct).ResponseAsync.ConfigureAwait(false);
            return true;
        }
        catch (RpcException) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        catch (RpcException e) when (RejectedVisibility(e.StatusCode)) { throw new SubagentVisibilityRejectedException(); }
        catch (RpcException) { return false; } // Uncertain outcome; no agent error text surfaces.
    }

    public async Task<bool> ReopenAsync(string conversation, CancellationToken token)
    {
        RefuseSubagentVisibility(conversation, nameof(conversation), parentScoped: false);
        token.ThrowIfCancellationRequested();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var ct = linked.Token;
        try
        {
            // Best-effort per the service: an empty reply confirms the write.
            await client.ReopenSubAgentAsync(new Wire.ReopenSubAgentRequest { ConversationId = conversation },
                deadline: DateTime.UtcNow.AddSeconds(10), cancellationToken: ct).ResponseAsync.ConfigureAwait(false);
            return true;
        }
        catch (RpcException) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        catch (RpcException e) when (RejectedVisibility(e.StatusCode)) { throw new SubagentVisibilityRejectedException(); }
        catch (RpcException) { return false; } // Uncertain outcome; no agent error text surfaces.
    }

    // Terminal parity (tab_visibility.go): these codes mean the write was refused,
    // never applied; anything else leaves the outcome uncertain.
    private static bool RejectedVisibility(StatusCode code) => code is StatusCode.InvalidArgument or
        StatusCode.PermissionDenied or StatusCode.Unauthenticated or StatusCode.FailedPrecondition or
        StatusCode.Unimplemented;

    /// <param name="parentScoped">True when the id is the parent conversation
    /// itself; child conversation ids are never compared against the pinned
    /// parent conversation (source/clients/desktop/TaskMessages.cs checks the
    /// pin against the parent, never the child).</param>
    private void RefuseSubagentVisibility(string conversation, string name, bool parentScoped)
    {
        if (viewer) throw new InvalidOperationException("Read-only viewer.");
        ArgumentException.ThrowIfNullOrWhiteSpace(conversation, name);
        if (parentScoped && pin != null && pin.Conversation != conversation)
            throw new InvalidOperationException("Wrong pinned conversation.");
    }
}
