using Grpc.Core;
using Wire = global::Agent;

namespace Cercano.Desktop;

// Runtime process controls, mirroring the terminal /m dashboard: start (90s),
// stop (15s), restart (90s), online catalog refresh (30s), RAM estimate (20s)
// and the 3s status snapshot. Every call is a single wire call, never retried,
// and never surfaces server or agent error text.
public interface IRuntimeControlSession
{
    Task<Wire.RuntimeInstance> StartModelAsync(string runtime, string modelId, CancellationToken token);
    Task<bool> StopModelAsync(string instanceId, CancellationToken token);
    Task<Wire.RuntimeInstance> RestartModelAsync(string instanceId, string runtime, string modelId, CancellationToken token);
    Task<bool> RefreshCatalogAsync(CancellationToken token);
    Task<Wire.GetModelRAMEstimateResponse> EstimateRamAsync(Wire.RuntimeModel model, CancellationToken token);
    Task<Wire.GetRuntimeStatusResponse> RuntimeStatusAsync(CancellationToken token);
}

public sealed partial class AgentSession : IRuntimeControlSession
{
    public const string ViewerRefusal = "Read-only viewer.";
    public const string StartFailure = "The agent did not start the model. Check the inventory before trying again.";
    public const string StopFailure = "The agent did not stop the model. Check the inventory before trying again.";
    public const string RestartFailure = "The agent did not restart the model. Check the inventory before trying again.";
    public const string CatalogFailure = "The agent could not refresh the online catalog. Try again later.";

    private void RefuseRuntimeControl()
    {
        if (viewer) throw new InvalidOperationException(ViewerRefusal);
    }

    public async Task<Wire.RuntimeInstance> StartModelAsync(string runtime, string modelId, CancellationToken token)
    {
        RefuseRuntimeControl();
        ArgumentException.ThrowIfNullOrWhiteSpace(runtime);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var ct = linked.Token;
        ct.ThrowIfCancellationRequested();
        try
        {
            using var call = client.StartRuntimeModelAsync(new Wire.StartRuntimeModelRequest
            { Runtime = runtime, ModelId = modelId },
                deadline: DateTime.UtcNow.AddSeconds(90), cancellationToken: ct);
            var result = await call.ResponseAsync.ConfigureAwait(false);
            if (!result.Ok || result.Error.Length > 0) throw new InvalidOperationException(StartFailure);
            return result.Instance;
        }
        catch (RpcException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (RpcException)
        {
            // The call may already have taken effect. Do not retry or expose RPC details.
            throw new InvalidOperationException(StartFailure);
        }
    }

    public async Task<bool> StopModelAsync(string instanceId, CancellationToken token)
    {
        RefuseRuntimeControl();
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var ct = linked.Token;
        ct.ThrowIfCancellationRequested();
        try
        {
            using var call = client.StopRuntimeModelAsync(new Wire.StopRuntimeModelRequest { InstanceId = instanceId },
                deadline: DateTime.UtcNow.AddSeconds(15), cancellationToken: ct);
            var result = await call.ResponseAsync.ConfigureAwait(false);
            if (!result.Ok || result.Error.Length > 0) throw new InvalidOperationException(StopFailure);
            return true;
        }
        catch (RpcException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (RpcException)
        {
            throw new InvalidOperationException(StopFailure);
        }
    }

    public async Task<Wire.RuntimeInstance> RestartModelAsync(string instanceId, string runtime, string modelId,
        CancellationToken token)
    {
        RefuseRuntimeControl();
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(runtime);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var ct = linked.Token;
        ct.ThrowIfCancellationRequested();
        try
        {
            using var call = client.RestartRuntimeAsync(new Wire.RestartRuntimeRequest
            { InstanceId = instanceId, Runtime = runtime, ModelId = modelId },
                deadline: DateTime.UtcNow.AddSeconds(90), cancellationToken: ct);
            var result = await call.ResponseAsync.ConfigureAwait(false);
            if (!result.Ok || result.Error.Length > 0) throw new InvalidOperationException(RestartFailure);
            return result.Instance;
        }
        catch (RpcException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (RpcException)
        {
            throw new InvalidOperationException(RestartFailure);
        }
    }

    public async Task<bool> RefreshCatalogAsync(CancellationToken token)
    {
        RefuseRuntimeControl();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var ct = linked.Token;
        ct.ThrowIfCancellationRequested();
        try
        {
            using var call = client.RefreshOnlineCatalogAsync(new Wire.RefreshOnlineCatalogRequest(),
                deadline: DateTime.UtcNow.AddSeconds(30), cancellationToken: ct);
            var result = await call.ResponseAsync.ConfigureAwait(false);
            if (result.Error.Length > 0) throw new InvalidOperationException(CatalogFailure);
            return true;
        }
        catch (RpcException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (RpcException)
        {
            throw new InvalidOperationException(CatalogFailure);
        }
    }

    public async Task<Wire.GetModelRAMEstimateResponse> EstimateRamAsync(Wire.RuntimeModel model, CancellationToken token)
    {
        RefuseRuntimeControl();
        ArgumentNullException.ThrowIfNull(model);
        // Downloaded models are estimated from their local inventory entry; remote
        // catalog models from their catalog reference, mirroring the terminal.
        var local = model.DownloadState.Equals("downloaded", StringComparison.OrdinalIgnoreCase) ||
            (model.Path.Length > 0 && model.DownloadState.Length == 0);
        var request = local
            ? new Wire.GetModelRAMEstimateRequest { Runtime = model.Runtime, ModelId = model.Id }
            : new Wire.GetModelRAMEstimateRequest { CatalogId = model.CatalogId, CatalogSource = model.CatalogSource };
        if (request.Runtime.Length == 0 && request.CatalogId.Length == 0)
            throw new ArgumentException("The model has neither a runtime id nor a catalog reference.", nameof(model));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var ct = linked.Token;
        ct.ThrowIfCancellationRequested();
        try
        {
            using var call = client.GetModelRAMEstimateAsync(request,
                deadline: DateTime.UtcNow.AddSeconds(20), cancellationToken: ct);
            return await call.ResponseAsync.ConfigureAwait(false);
        }
        catch (RpcException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        // Reads keep the RpcException so callers can degrade gracefully.
    }

    public async Task<Wire.GetRuntimeStatusResponse> RuntimeStatusAsync(CancellationToken token)
    {
        RefuseRuntimeControl();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var ct = linked.Token;
        ct.ThrowIfCancellationRequested();
        try
        {
            using var call = client.GetRuntimeStatusAsync(new Wire.GetRuntimeStatusRequest(),
                deadline: DateTime.UtcNow.AddSeconds(3), cancellationToken: ct);
            return await call.ResponseAsync.ConfigureAwait(false);
        }
        catch (RpcException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
    }
}
