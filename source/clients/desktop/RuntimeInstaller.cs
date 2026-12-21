using Google.Protobuf;
using Grpc.Core;
using Wire = global::Agent;

namespace Cercano.Desktop;

public interface IRuntimeInstaller
{
    string Address { get; }
    Task<bool> InstallLlamaAsync(IProgress<int> progress, CancellationToken token);
}

public sealed partial class AgentSession : IRuntimeInstaller
{
    public async Task<bool> InstallLlamaAsync(IProgress<int> progress, CancellationToken token)
    {
        if (viewer || IsPinned) throw new InvalidOperationException("Runtime installation is disabled for this session.");
        ArgumentNullException.ThrowIfNull(progress);
        token.ThrowIfCancellationRequested();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var ct = linked.Token;

        try
        {
            ct.ThrowIfCancellationRequested();
            using var call = client.InstallOpenRuntime(new Wire.InstallOpenRuntimeRequest { Runtime = "llama_server" },
                cancellationToken: ct);
            var lines = 0;
            var terminal = false;
            while (await call.ResponseStream.MoveNext(ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                var frame = call.ResponseStream.Current;
                if (terminal || frame.Error.Length != 0) return false;
                if (frame.Done)
                {
                    if (!frame.Ok || frame.Line.Length != 0) return false;
                    terminal = true;
                }
                else
                {
                    if (frame.Ok || lines == int.MaxValue) return false;
                    // A blank output line is also a line; never forward installer text.
                    progress.Report(++lines);
                }
            }
            ct.ThrowIfCancellationRequested();
            return terminal;
        }
        catch (Exception error) when (error is RpcException or InvalidProtocolBufferException ||
            (ct.IsCancellationRequested && error is (OperationCanceledException or ObjectDisposedException)))
        {
            // The install may already have started. Do not retry or expose RPC details.
            token.ThrowIfCancellationRequested();
            return false;
        }
    }
}
