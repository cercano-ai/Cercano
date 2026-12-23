using Grpc.Core;
using Wire = global::Agent;

namespace Cercano.Desktop;

public interface INextPromptSession
{
    /// "" means no suggestion.
    Task<string> SuggestNextAsync(string chat, CancellationToken token);
}

public sealed partial class AgentSession : INextPromptSession
{
    public async Task<string> SuggestNextAsync(string chat, CancellationToken token)
    {
        // The terminal treats the suggestion as optional: refusals and failures all mean
        // "" (none), never an error (source/clients/cli/internal/ui/model.go:933).
        if (string.IsNullOrWhiteSpace(chat)) return "";
        if (viewer || pin != null && pin.Conversation != chat) return "";
        token.ThrowIfCancellationRequested();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var ct = linked.Token;
        try
        {
            // The terminal fetch uses a 6-second timeout (source/clients/cli/internal/ui/model.go:938).
            var response = await client.SuggestNextPromptAsync(
                new Wire.SuggestNextPromptRequest { ConversationId = chat },
                deadline: DateTime.UtcNow.AddSeconds(6), cancellationToken: ct).ResponseAsync.ConfigureAwait(false);
            // The terminal trims the result (source/clients/cli/internal/ui/model.go:933).
            var suggestion = response.Suggestion.Trim();
            if (suggestion.Length > 2_000 || suggestion.Contains('\0')) return "";
            return suggestion;
        }
        catch (RpcException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (RpcException)
        {
            // As the terminal: any error means no suggestion (source/clients/cli/internal/ui/model.go:933).
            return "";
        }
    }
}
