using Grpc.Core;
using Wire = global::Agent;

namespace Cercano.Desktop;

public interface ICloudRemoval
{
    Task<bool> RemoveAccountAsync(string name, CancellationToken token);
}

public sealed partial class AgentSession : ICloudRemoval
{
    public async Task<bool> RemoveAccountAsync(string name, CancellationToken token)
    {
        if (isolated || viewer) throw new InvalidOperationException("Cloud account removal is disabled for this session.");
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var ct = request.Token;
        ct.ThrowIfCancellationRequested();

        try
        {
            using var call = client.RemoveCloudProfileAsync(new Wire.RemoveCloudProfileRequest { Name = name },
                deadline: DateTime.UtcNow.AddSeconds(5), cancellationToken: ct);
            var response = await call.ResponseAsync.ConfigureAwait(false);
            return response.Ok && response.Error.Length == 0;
        }
        catch (RpcException)
        {
            // The agent may have applied the removal before the call failed. Do not retry or expose its details.
            return false;
        }
    }
}
