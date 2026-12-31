using Wire = global::Agent;

namespace Cercano.Desktop;

// Phase 5 count contract binding: GetOrganizerCounts answers for the agent's whole history
// without any model call, so the invitation does not depend on how much of the list was loaded.
// Older agents answer UNIMPLEMENTED; the RpcException passes through unchanged so
// WorkspaceViewModel can fall back to the discovered list.
public sealed partial class AgentSession : IOrganizerCountSession
{
    public async Task<OrganizerCounts> GetOrganizerCountsAsync(CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException("Read-only viewer.");
        using var call = client.GetOrganizerCountsAsync(new Wire.GetOrganizerCountsRequest(),
            deadline: DateTime.UtcNow.Add(ProjectDeadline), cancellationToken: token);
        return FromWire(await call.ResponseAsync.ConfigureAwait(false));
    }

    // Negative counts are not meaningful; clamp rather than show them.
    internal static OrganizerCounts FromWire(Wire.OrganizerCounts reply) =>
        new(Math.Max(0, reply.UnfiledChats), Math.Max(0, reply.ArchivedUnfiledChats), reply.Truncated);
}
