using Grpc.Core;

namespace Cercano.Desktop;

public interface IRoutingSession
{
    bool IsPinned { get; }
    Task<Agent.RoutingSnapshot> ReadRoutesAsync(CancellationToken token);
    Task<string> SaveRoutesAsync(Agent.RoutingAssignments expected, Agent.RoutingAssignments draft, CancellationToken token);
}

public sealed partial class AgentSession : IRoutingSession
{
    public async Task<Agent.RoutingSnapshot> ReadRoutesAsync(CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        using var call = client.GetCloudProvidersAsync(new(), deadline: DateTime.UtcNow.AddSeconds(15), cancellationToken: linked.Token);
        var catalog = await call.ResponseAsync.ConfigureAwait(false);
        if (catalog.Assignments == null) throw new InvalidOperationException("Routing unavailable.");
        var result = new Agent.RoutingSnapshot { Assignments = catalog.Assignments };
        // Match the terminal's first match on profile name. The footer needs
        // effective models, but the routing snapshot need not retain account details.
        result.Profiles.Add(catalog.CustomProfiles.Concat(catalog.Providers.SelectMany(p => p.Profiles))
            .DistinctBy(p => p.Name).Select(p => new Agent.CloudProfileInfo
            {
                Name = p.Name, ProfileLabel = p.ProfileLabel, Provider = p.Provider,
                EffectiveQualityModels = { p.EffectiveQualityModels }
            }));
        return result;
    }

    public async Task<string> SaveRoutesAsync(Agent.RoutingAssignments expected, Agent.RoutingAssignments draft, CancellationToken token)
    {
        if (viewer || ControlLost.IsCompleted) throw new InvalidOperationException();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        linked.Token.ThrowIfCancellationRequested();
        var request = new Agent.CompareAndUpdateRoutingRequest { Expected = expected.Clone(), Assignments = draft.Clone() };
        if (request.Assignments.Equals(request.Expected)) return "No routing changes.";
        if (draft.SecondaryRedirect == "local" && draft.LocalRedirect == "secondary")
            return "Local and Secondary cannot redirect to each other.";
        Agent.UpdateRoutingAssignmentsResponse result;
        try
        {
            using var call = client.CompareAndUpdateRoutingAsync(request, deadline: DateTime.UtcNow.AddSeconds(15), cancellationToken: linked.Token);
            result = await call.ResponseAsync.ConfigureAwait(false);
        }
        catch (RpcException e) when (e.StatusCode == StatusCode.Aborted) { return "Routing changed on the agent. Review the new settings before saving."; }
        catch (RpcException e) when (e.StatusCode == StatusCode.Unimplemented) { return "Update the agent to save routing changes."; }
        catch (RpcException) { return "Save not confirmed. Check the agent before trying again."; }
        if (!result.Ok) return "The agent did not accept the routing changes.";
        try
        {
            var saved = await ReadRoutesAsync(linked.Token).ConfigureAwait(false);
            if (!saved.Assignments.Equals(request.Assignments)) return "The saved routes differ from the requested settings. Review the current routes.";
            return result.Warning.Length == 0 ? "Routing saved." : "Routing saved, but the agent could not apply all changes.";
        }
        catch (Exception e) when (e is RpcException or InvalidOperationException or IOException)
        { return "The agent accepted the changes, but the saved routes could not be verified."; }
    }
}
