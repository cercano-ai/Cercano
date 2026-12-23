using System.Runtime.CompilerServices;
using Grpc.Core;
using Wire = global::Agent;

namespace Cercano.Desktop;

public enum ContextRebuild { Full, Incremental, ClearOnly }

public sealed record CompactionState(long FrozenThrough, int FrozenTurns, int LiveTurns, int CompactedSegments, int RawTokens, int SentTokens, string Summary, bool Compacting);

public sealed record ContextProgress(string Line, bool Done, bool Ok, int PreTokens, int PostTokens);

public interface IContextMaintenanceSession
{
    Task<CompactionState> ReadCompactionAsync(string chat, CancellationToken token);
    Task<(int Pre, int Post, int Stubbed)> ElideAsync(string chat, CancellationToken token);
    IAsyncEnumerable<ContextProgress> RebuildAsync(string chat, ContextRebuild mode, CancellationToken token);
}

public sealed partial class AgentSession : IContextMaintenanceSession
{
    public async Task<CompactionState> ReadCompactionAsync(string chat, CancellationToken token)
    {
        // Same refusals as IContextReview.ReviewTurnsAsync (ContextEditor.cs).
        if (viewer || pin != null && pin.Conversation != chat) throw new InvalidOperationException();
        token.ThrowIfCancellationRequested();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var ct = linked.Token;
        try
        {
            // One call only. The terminal's context viewer polls compaction state with a
            // 2-second timeout (source/clients/cli/internal/ui/context_view.go:52).
            var response = await client.GetCompactionStateAsync(
                new Wire.GetCompactionStateRequest { ConversationId = chat },
                deadline: DateTime.UtcNow.AddSeconds(2), cancellationToken: ct).ResponseAsync.ConfigureAwait(false);
            return new CompactionState(response.FrozenThrough, response.FrozenTurns, response.LiveTurns,
                response.CompactedSegments, response.RawTokens, response.SentTokens,
                response.ConsolidatedSummary, response.Compacting);
        }
        catch (RpcException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
    }

    public async Task<(int Pre, int Post, int Stubbed)> ElideAsync(string chat, CancellationToken token)
    {
        // Same refusals as IContextEditSession writes (ContextEditSession.cs).
        if (viewer) throw new InvalidOperationException("Read-only viewer.");
        if (pin != null && pin.Conversation != chat) throw new InvalidOperationException("Wrong pinned conversation.");
        ArgumentException.ThrowIfNullOrWhiteSpace(chat);
        token.ThrowIfCancellationRequested();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var ct = linked.Token;
        try
        {
            // One call only. The terminal issues ElideContext on context.Background() —
            // no deadline (source/clients/cli/internal/ui/context_regen.go:46); rely on cancellation.
            var response = await client.ElideContextAsync(
                new Wire.ElideContextRequest { ConversationId = chat },
                cancellationToken: ct).ResponseAsync.ConfigureAwait(false);
            return (response.PreTokens, response.PostTokens, response.Stubbed);
        }
        catch (RpcException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
    }

    public async IAsyncEnumerable<ContextProgress> RebuildAsync(string chat, ContextRebuild mode,
        [EnumeratorCancellation] CancellationToken token)
    {
        // Same refusals as IContextEditSession writes (ContextEditSession.cs).
        if (viewer) throw new InvalidOperationException("Read-only viewer.");
        if (pin != null && pin.Conversation != chat) throw new InvalidOperationException("Wrong pinned conversation.");
        ArgumentException.ThrowIfNullOrWhiteSpace(chat);
        token.ThrowIfCancellationRequested();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var ct = linked.Token;
        // incremental and clear_only are mutually exclusive on the wire (agent.proto;
        // source/server/internal/hostsvc/persistence/persistence.go:1422-1423 rejects both together).
        var request = new Wire.RegenerateContextRequest
        {
            ConversationId = chat,
            Incremental = mode == ContextRebuild.Incremental,
            ClearOnly = mode == ContextRebuild.ClearOnly
        };
        // One call only. The terminal opens the regen stream on context.Background() —
        // no deadline (source/clients/cli/internal/ui/context_regen.go:76); rely on cancellation.
        using var call = client.RegenerateContext(request, cancellationToken: ct);
        var stream = call.ResponseStream;
        var done = false;
        while (true)
        {
            Wire.RegenerateContextProgress? frame = null;
            try
            {
                if (await stream.MoveNext(ct).ConfigureAwait(false)) frame = stream.Current;
            }
            catch (RpcException) when (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }
            if (frame != null && done)
                throw new InvalidOperationException("Context rebuild sent frames after the terminal frame.");
            if (frame == null)
            {
                if (!done) throw new IOException("Context rebuild ended early.");
                yield break;
            }
            if (frame.Done)
            {
                if (!frame.Ok) throw new InvalidOperationException("Context rebuild failed.");
                done = true;
                yield return new ContextProgress(frame.Line, true, true, frame.PreTokens, frame.PostTokens);
            }
            else
            {
                // A mid-stream error frame is the terminal's frame.Err case
                // (source/clients/cli/internal/ui/context_regen.go:105); never forward the text.
                if (frame.Error.Length != 0) throw new InvalidOperationException("Context rebuild failed.");
                yield return new ContextProgress(frame.Line, false, frame.Ok, frame.PreTokens, frame.PostTokens);
            }
        }
    }
}
