using Grpc.Core;
using Wire = global::Agent;

namespace Cercano.Desktop;

public sealed record ToolCallDetail(string ToolName, string ArgsJson, string Result, bool IsError, int StartLine);

public interface IToolDetailSession
{
    Task<ToolCallDetail?> ReadToolCallAsync(string chat, string toolUseId, CancellationToken token);
}

public sealed partial class AgentSession : IToolDetailSession
{
    public async Task<ToolCallDetail?> ReadToolCallAsync(string chat, string toolUseId, CancellationToken token)
    {
        // Same refusals as IContextReview.ReviewTurnsAsync (ContextEditor.cs).
        if (viewer || pin != null && pin.Conversation != chat) throw new InvalidOperationException();
        ArgumentException.ThrowIfNullOrWhiteSpace(chat);
        ArgumentException.ThrowIfNullOrWhiteSpace(toolUseId);
        token.ThrowIfCancellationRequested();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var ct = linked.Token;
        try
        {
            // One call only; a missing entry ("not in the saved transcript yet") is null, not an error.
            // The terminal fetch uses a 5-second timeout (source/clients/cli/internal/ui/model.go:876).
            var response = await client.GetToolCallAsync(
                new Wire.GetToolCallRequest { ConversationId = chat, ToolUseId = toolUseId },
                deadline: DateTime.UtcNow.AddSeconds(5), cancellationToken: ct).ResponseAsync.ConfigureAwait(false);
            if (!response.Found) return null;
            return new ToolCallDetail(response.ToolName, response.ArgsJson, response.Result, response.IsError, response.StartLine);
        }
        catch (RpcException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
    }
}
