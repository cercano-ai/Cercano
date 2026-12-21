using Grpc.Core;
using System.Runtime.CompilerServices;

namespace Cercano.Desktop;

internal interface IRuntimeFeed
{
    IAsyncEnumerable<Agent.OpenRuntimeStatus?> RuntimeUpdates(CancellationToken token);
}

public sealed partial class AgentSession : IRuntimeFeed
{
    public async IAsyncEnumerable<Agent.OpenRuntimeStatus?> RuntimeUpdates([EnumeratorCancellation] CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var connection = client;
        using var events = connection.SubscribeEvents(new(), cancellationToken: request.Token);
        // Start listening before fetching the initial snapshot. The agent sends no initial event.
        using var snapshot = connection.GetOpenRuntimeStatusAsync(new(), deadline: DateTime.UtcNow.AddSeconds(3),
            cancellationToken: request.Token);
        Agent.OpenRuntimeStatus? initial = null;
        try { initial = (await snapshot.ResponseAsync.ConfigureAwait(false)).Status; }
        catch (RpcException e) when (e.StatusCode is StatusCode.DeadlineExceeded or StatusCode.Unimplemented) { }
        yield return initial;
        while (await events.ResponseStream.MoveNext(request.Token).ConfigureAwait(false))
            if (events.ResponseStream.Current.OpenRuntimeStatusChanged is { } change)
                yield return change.Status;
    }
}

public sealed partial class WorkspaceViewModel
{
    private CancellationTokenSource? runtimeReader;
    public string RuntimeLabel { get; private set; } = "";

    private async Task FollowRuntimeAsync()
    {
        runtimeReader?.Cancel();
        RuntimeLabel = "";
        Changed(nameof(RuntimeLabel));
        if (Viewing || agent is not IRuntimeFeed source) return;
        using var read = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        runtimeReader = read;
        try
        {
            // A retry starts a new read pair on this session. Only the connection
            // owner can replace a failed pinned transport and revalidate authority.
            for (int retry = 0; !read.IsCancellationRequested && !Viewing; retry++)
            {
                try
                {
                    await foreach (var state in source.RuntimeUpdates(read.Token))
                    {
                        if (read.IsCancellationRequested || Viewing) return;
                        RuntimeLabel = state == null || !RuntimeConfig.Names.Contains(state.Runtime) ? "Runtime unknown" :
                            state.Runtime + " · " + (state.Downloading ? "downloading" : state.Ok ? "ready" : "not ready");
                        Changed(nameof(RuntimeLabel));
                    }
                    return;
                }
                catch (RpcException error) when (error.StatusCode == StatusCode.Unavailable && retry < 3)
                {
                    if (read.IsCancellationRequested || Viewing) return;
                    RuntimeLabel = "Reconnecting runtime updates…";
                    Changed(nameof(RuntimeLabel));
                    await Task.Delay(500 << retry, read.Token);
                }
            }
        }
        catch (Exception e) when (e is RpcException or IOException or InvalidOperationException or OperationCanceledException) { }
        finally
        {
            if (runtimeReader == read)
            {
                runtimeReader = null;
                if (!read.IsCancellationRequested && !Viewing)
                {
                    RuntimeLabel = "Runtime updates unavailable";
                    Changed(nameof(RuntimeLabel));
                }
            }
        }
    }
}
