using Grpc.Core;
using Wire = global::Agent;

namespace Cercano.Desktop;

public interface ICloudInventory
{
    Task<IReadOnlyList<CloudAccount>> AccountsAsync(CancellationToken token);
}

// Name is the agent's stable key. Label is an optional display name chosen by the user.
public sealed record CloudAccount(string Name, string Provider, bool Active, bool AcceptsKey = false,
    string Label = "", CloudQuality? Quality = null)
{
    public string DisplayName => Label.Length != 0 ? Label : Name;
}

public sealed partial class AgentSession : ICloudInventory
{
    public async Task<IReadOnlyList<CloudAccount>> AccountsAsync(CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException("Cloud accounts are unavailable in viewer mode.");
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var ct = request.Token;
        ct.ThrowIfCancellationRequested();
        try
        {
            using var call = client.GetCloudProfilesAsync(new Wire.GetCloudProfilesRequest(),
                deadline: DateTime.UtcNow.AddSeconds(15), cancellationToken: ct);
            var response = await call.ResponseAsync.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return Array.AsReadOnly(response.Profiles.Select(profile => new CloudAccount(profile.Name, profile.Provider,
                response.Active.Length != 0 && string.Equals(profile.Name, response.Active, StringComparison.Ordinal),
                profile.Route is not ("subscription" or "chatgpt") && profile.Flavor is not ("" or "responses"),
                profile.ProfileLabel, CloudQuality.From(profile))).ToArray());
        }
        catch (RpcException)
        {
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException("Could not load cloud accounts.");
        }
    }
}
