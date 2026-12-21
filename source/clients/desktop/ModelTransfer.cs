using Grpc.Core;
using Wire = global::Agent;

namespace Cercano.Desktop;

public enum ModelAction { Download, Cancel, Delete }

public interface IModelTransfer
{
    string Address { get; }
    Task<bool> TransferAsync(ModelAction action, Wire.RuntimeModel model, CancellationToken token);
}

public sealed partial class AgentSession : IModelTransfer
{
    public async Task<bool> TransferAsync(ModelAction action, Wire.RuntimeModel model, CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException("Model transfers are disabled for viewers.");
        ArgumentNullException.ThrowIfNull(model);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var ct = linked.Token;
        ct.ThrowIfCancellationRequested();
        var options = new CallOptions(deadline: DateTime.UtcNow.AddSeconds(15), cancellationToken: ct);

        try
        {
            switch (action)
            {
                case ModelAction.Download:
                {
                    using var call = client.DownloadRuntimeModelAsync(new Wire.DownloadRuntimeModelRequest
                    {
                        Runtime = model.Runtime, ModelId = model.Id,
                        CatalogId = model.CatalogId, CatalogSource = model.CatalogSource
                    }, options);
                    var result = await call.ResponseAsync.ConfigureAwait(false);
                    return result.Ok && result.Error.Length == 0;
                }
                case ModelAction.Cancel:
                {
                    using var call = client.CancelRuntimeModelDownloadAsync(new Wire.CancelRuntimeModelDownloadRequest
                    {
                        Runtime = model.Runtime, ModelId = model.Id
                    }, options);
                    var result = await call.ResponseAsync.ConfigureAwait(false);
                    return result.Ok && result.Error.Length == 0;
                }
                case ModelAction.Delete:
                {
                    using var call = client.DeleteRuntimeModelAsync(new Wire.DeleteRuntimeModelRequest
                    {
                        Runtime = model.Runtime, ModelId = model.Id
                    }, options);
                    var result = await call.ResponseAsync.ConfigureAwait(false);
                    return result.Ok && result.Error.Length == 0;
                }
                default:
                    throw new ArgumentOutOfRangeException(nameof(action));
            }
        }
        catch (RpcException)
        {
            // The action may already have been applied. Do not retry or expose RPC details.
            return false;
        }
    }
}
