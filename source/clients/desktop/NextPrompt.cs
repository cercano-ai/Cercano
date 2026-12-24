using Grpc.Core;

namespace Cercano.Desktop;

public sealed partial class WorkspaceViewModel
{
    // One suggestion slot, cleared whenever the selection or the session changes.
    // Mirrors the terminal's "what to do next" ghost prompt: shown in the empty
    // composer, accepted with Tab, never a setting (source/clients/cli/internal/ui/model.go).
    private string nextPrompt = "";
    private string nextPromptChat = "";

    // "" unless the selected owned chat has a pending follow-up suggestion.
    public string Suggestion => !Viewing && nextPrompt.Length != 0 && nextPromptChat == Selected?.Id
        ? nextPrompt : "";

    internal void ShowSuggestion(string chat, string text)
    {
        if (string.IsNullOrWhiteSpace(text) || Viewing || Selected?.Id != chat || !Owns(chat)) return;
        nextPromptChat = chat;
        nextPrompt = text;
        Changed(nameof(Suggestion));
    }

    internal void ClearSuggestion()
    {
        if (nextPrompt.Length == 0) return;
        nextPrompt = "";
        nextPromptChat = "";
        Changed(nameof(Suggestion));
    }

    internal void StartSuggestionFetch()
    {
        if (Viewing || Selected is not { } chat || !Owns(chat.Id) ||
            agent is not INextPromptSession session || lifetime.IsCancellationRequested) return;
        var id = chat.Id;
        var generation = inventoryVersion;
        // Like the profile follower: bounded by the workspace lifetime plus a cap,
        // dropped silently when the chat or session is no longer current.
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        _ = FetchNextPromptAsync(session, id, generation, timeout);
    }

    private async Task FetchNextPromptAsync(INextPromptSession session, string id, long generation,
        CancellationTokenSource timeout)
    {
        try
        {
            var text = await session.SuggestNextAsync(id, timeout.Token);
            if (text.Length == 0) return;
            // A result for a chat or session that is no longer current is dropped.
            if (!ReferenceEquals(agent, session) || generation != inventoryVersion || Selected?.Id != id) return;
            ShowSuggestion(id, text);
        }
        catch (Exception e) when (e is RpcException or InvalidOperationException or IOException
            or OperationCanceledException or ArgumentException)
        {
            // The suggestion is best effort; failures stay silent.
        }
        finally { timeout.Dispose(); }
    }
}
