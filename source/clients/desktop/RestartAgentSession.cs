using Grpc.Core;
using Wire = global::Agent;

namespace Cercano.Desktop;

// Outcome of one ShutdownAgent request, mapped in the workspace to the fixed
// statuses of the terminal (source/clients/cli/internal/ui/shutdown_decision.go,
// dispatchShutdown). The value never carries agent text: transport details,
// paths and credentials stay suppressed.
public enum RestartAgentOutcome { Succeeded, Rejected, Incomplete, Failed }

public interface IRestartAgentSession
{
    // Pinned (dev-host) sessions are refused by the workspace before any RPC,
    // mirroring shutdown_decision.go: generation-aware restart is not
    // implemented, so the exact host must keep running.
    bool Pinned { get; }

    /// One ShutdownAgent call on the terminal's two-second budget, never retried.
    Task<RestartAgentOutcome> RestartAgentAsync(string reason, CancellationToken token);
}

public sealed partial class AgentSession : IRestartAgentSession
{
    public bool Pinned => IsPinned;

    public async Task<RestartAgentOutcome> RestartAgentAsync(string reason, CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException("Read-only viewer.");
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        token.ThrowIfCancellationRequested();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var ct = linked.Token;
        try
        {
            // One call only. The terminal wraps RequestShutdown in a 2-second
            // timeout (source/clients/cli/internal/ui/shutdown_decision.go); mirror
            // it with a deadline.
            var response = await client.ShutdownAgentAsync(
                new Wire.ShutdownAgentRequest { Reason = reason, StatusOnly = false },
                deadline: DateTime.UtcNow.AddSeconds(2), cancellationToken: ct).ResponseAsync.ConfigureAwait(false);
            if (!response.Accepted) return RestartAgentOutcome.Rejected;
            // Accepted is not retirement: only the explicit successful lifecycle
            // phase authorizes completion (agentclient.ShutdownSucceeded,
            // source/server/pkg/agentclient/client.go:3057). Complete alone can
            // also describe failed disposal, and missing or unknown phases
            // cannot authorize a restart.
            return response.Complete && response.Phase == "complete"
                ? RestartAgentOutcome.Succeeded : RestartAgentOutcome.Incomplete;
        }
        catch (RpcException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (RpcException)
        {
            // A transport failure is unknown, never evidence of completion. The
            // request may already have reached the host: never retried, and the
            // error text is not shown to the user.
            return RestartAgentOutcome.Failed;
        }
    }
}
