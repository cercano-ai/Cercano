using System.Runtime.CompilerServices;
using Grpc.Core;
using Wire = global::Agent;

namespace Cercano.Desktop;

public interface IExportSession
{
    /// Raw conversation context JSON (unary; the terminal's writeExport in
    /// source/clients/cli/internal/ui/model.go:5409 names the file and the
    /// caller supplies the path, so the desktop's picker decides where it lands).
    Task<string> ExportContextAsync(string chat, CancellationToken token);
    /// Server-streamed trajectory export. Yields progress frames; the completed
    /// frame is validated here and never yielded with failure details attached.
    IAsyncEnumerable<Wire.ExportTrajectoryEvent> ExportTrajectoryAsync(string chat, string path, bool overwrite, CancellationToken token);
}

public sealed partial class AgentSession : IExportSession
{
    public async Task<string> ExportContextAsync(string chat, CancellationToken token)
    {
        RefuseExport(chat);
        token.ThrowIfCancellationRequested();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var ct = linked.Token;
        try
        {
            // One call only. The terminal's exportContextCmd wraps the call in a
            // 10-second timeout (source/clients/cli/internal/ui/model.go:5409-5437);
            // mirror it with a deadline.
            var response = await client.ExportContextAsync(
                new Wire.ExportContextRequest { ConversationId = chat },
                deadline: DateTime.UtcNow.AddSeconds(10), cancellationToken: ct).ResponseAsync.ConfigureAwait(false);
            return response.Json;
        }
        catch (RpcException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
    }

    public async IAsyncEnumerable<Wire.ExportTrajectoryEvent> ExportTrajectoryAsync(string chat, string path, bool overwrite,
        [EnumeratorCancellation] CancellationToken token)
    {
        RefuseExport(chat);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        token.ThrowIfCancellationRequested();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var ct = linked.Token;
        // One call only. The terminal opens the trajectory stream on
        // context.Background() with no deadline
        // (source/clients/cli/internal/ui/export_view.go:217); rely on cancellation.
        using var call = client.ExportTrajectory(
            new Wire.ExportTrajectoryRequest { ConversationId = chat, OutPath = path, Overwrite = overwrite },
            cancellationToken: ct);
        var stream = call.ResponseStream;
        var done = false;
        while (true)
        {
            Wire.ExportTrajectoryEvent? frame = null;
            try
            {
                if (await stream.MoveNext(ct).ConfigureAwait(false)) frame = stream.Current;
            }
            catch (RpcException) when (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }
            if (frame != null && done)
                throw new InvalidOperationException("Trajectory export sent frames after the terminal frame.");
            if (frame == null)
            {
                if (!done) throw new IOException("Trajectory export ended early.");
                yield break;
            }
            if (frame.PayloadCase == Wire.ExportTrajectoryEvent.PayloadOneofCase.Completed)
            {
                done = true;
                yield return frame;
            }
            else if (frame.PayloadCase == Wire.ExportTrajectoryEvent.PayloadOneofCase.Failed)
            {
                // A failure frame is terminal: the agent may have written part of the
                // bundle before failing, so never surface its text (and never retry).
                throw new InvalidOperationException("Trajectory export failed.");
            }
            else
            {
                // Progress and warning frames stream to the caller as-is; neither
                // carries terminal outcome details that must stay suppressed.
                yield return frame;
            }
        }
    }

    // Same shape as RefuseRollover (RolloverSession.cs): the pinned-chat refusal
    // comes after the argument validation so a blank chat always surfaces as
    // ArgumentException, never as the pin mismatch message.
    private void RefuseExport(string chat)
    {
        if (viewer) throw new InvalidOperationException("Read-only viewer.");
        ArgumentException.ThrowIfNullOrWhiteSpace(chat);
        if (pin != null && pin.Conversation != chat) throw new InvalidOperationException("Wrong pinned conversation.");
    }
}
