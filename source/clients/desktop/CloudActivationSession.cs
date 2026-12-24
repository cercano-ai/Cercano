using Grpc.Core;
using Wire = global::Agent;

namespace Cercano.Desktop;

public interface ICloudActivation
{
    Task<bool> ActivateAsync(string name, CancellationToken token);
}

public sealed partial class AgentSession : ICloudActivation
{
    public async Task<bool> ActivateAsync(string name, CancellationToken token)
    {
        if (isolated || viewer) throw new InvalidOperationException("Cloud account activation is disabled for this session.");
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var ct = request.Token;
        ct.ThrowIfCancellationRequested();
        try
        {
            // One call only, on the same five-second budget the terminal uses for
            // SetActiveCloudProfile (source/clients/cli/internal/slash/config.go:118).
            using var call = client.SetActiveCloudProfileAsync(new Wire.SetActiveCloudProfileRequest { Name = name },
                deadline: DateTime.UtcNow.AddSeconds(5), cancellationToken: ct);
            var response = await call.ResponseAsync.ConfigureAwait(false);
            return response.Ok && response.Error.Length == 0;
        }
        catch (RpcException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (RpcException)
        {
            // The agent may still have activated a different profile before the call
            // failed. Never retried, and the agent's error text is not shown to the user.
            return false;
        }
    }
}
