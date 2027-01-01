using Grpc.Core;

namespace Cercano.Desktop;

public interface IChatRecapSession
{
    Task<string?> ReadRecapAsync(string id, CancellationToken token);
}

/// <summary>Recap, current saved title and activity from one conversation read.</summary>
public sealed record ChatRefresh(string Recap, string Title, DateTimeOffset? LastActivity = null, bool Archived = false);

public interface IChatRefreshSession
{
    Task<ChatRefresh?> ReadChatAsync(string id, CancellationToken token);
}

public sealed partial class AgentSession : IChatRecapSession, IChatRefreshSession
{
    public async Task<ChatRefresh?> ReadChatAsync(string id, CancellationToken token)
    {
        using var call = client.GetConversationAsync(new() { ConversationId = id },
            deadline: DateTime.UtcNow.AddSeconds(10), cancellationToken: token);
        var conversation = await call.ResponseAsync.ConfigureAwait(false);
        return conversation.Id == id ? new(conversation.Recap, conversation.Title, ChatActivity.FromWire(conversation.LastTurnAt), conversation.Archived) : null;
    }

    public async Task<string?> ReadRecapAsync(string id, CancellationToken token)
    {
        using var call = client.GetConversationAsync(new() { ConversationId = id },
            deadline: DateTime.UtcNow.AddSeconds(10), cancellationToken: token);
        var conversation = await call.ResponseAsync.ConfigureAwait(false);
        return conversation.Id == id ? conversation.Recap : null;
    }
}

public sealed partial class WorkspaceViewModel
{
    private long inventoryVersion;
    private readonly Dictionary<string, object> recapRequests = new();

    public string? Recap => DisplayRecap(selected);
    public bool HasRecap => Recap != null;

    internal static string? DisplayRecap(ChatSummary? chat) =>
        string.IsNullOrWhiteSpace(chat?.Recap) ? null : chat.Recap;

    private void RecapChanged()
    {
        Changed(nameof(Recap));
        Changed(nameof(HasRecap));
    }

    // The host sends a recap only to the client that controls the chat. The foreground
    // session's list leaves it out for chats that a retained session still controls.
    private string ListedRecap(ChatSummary fresh) =>
        fresh.Recap.Length == 0 && retained.TryGetValue(fresh.Id, out var owner) && IsLiveOwner(owner)
            ? history.FirstOrDefault(c => c.Id == fresh.Id)?.Recap ?? "" : fresh.Recap;

    // Recap and suggestion are written from private history, so they go with control.
    private void ForgetPrivateSummary(string id)
    {
        if (Owns(id) || retained.TryGetValue(id, out var owner) && IsLiveOwner(owner)) return;
        if (nextPromptChat == id) ClearSuggestion();
        MarkMetadataWrite(id); // a list read before the loss must not bring the recap back
        if (history.FirstOrDefault(c => c.Id == id) is not { Recap.Length: > 0 } current) return;
        var updated = current with { Recap = "" };
        history = history.Select(c => c.Id == id ? updated : c).ToArray();
        var selectionUpdated = selected?.Id == id;
        if (selectionUpdated) selected = updated;
        Changed(nameof(Chats));
        Changed(nameof(Sidebar));
        if (!selectionUpdated) return;
        Changed(nameof(Selected));
        RecapChanged();
    }

    // A chat listed before this client controlled it has no recap yet.
    private void ReadOwnedRecap(string id)
    {
        if (agent is not ITurnSession service || recapRequests.ContainsKey(id) ||
            history.FirstOrDefault(c => c.Id == id) is not { Recap.Length: 0 }) return;
        var request = new object();
        recapRequests[id] = request;
        _ = RefreshRecapAsync(service, id, request, inventoryVersion, lifetime);
    }

    private void ForgetRecapRequest(string id, object request)
    {
        if (recapRequests.GetValueOrDefault(id) == request) recapRequests.Remove(id);
    }

    private async Task RefreshRecapAsync(ITurnSession service, string id, object request,
        long version, CancellationToken token)
    {
        try
        {
            if (service is not (IChatRefreshSession or IChatRecapSession) || !IsCurrent()) return;
            // A manual rename that starts or finishes after this read was issued wins over its title.
            var edit = TitleEdit(id);
            var archiveEdit = ArchiveEdit(id);
            string? recap, title = null;
            bool? archived = null;
            DateTimeOffset? lastActivity = null;
            try
            {
                if (service is IChatRefreshSession refresh)
                {
                    var read = await refresh.ReadChatAsync(id, token);
                    (recap, title, lastActivity, archived) = (read?.Recap, read?.Title, read?.LastActivity, read?.Archived);
                }
                else recap = await ((IChatRecapSession)service).ReadRecapAsync(id, token);
            }
            catch (Exception ex) when (ex is RpcException or OperationCanceledException or IOException or InvalidOperationException)
            {
                // This is best effort. Keep the last known recap and the turn status.
                return;
            }

            if (recap == null || !IsCurrent()) return;
            var current = history.FirstOrDefault(c => c.Id == id);
            if (current == null) return;
            // The agent may replace the provisional first-prompt title with its own (derived or
            // generated) title; a blank title or one older than a manual rename never applies.
            var newTitle = !string.IsNullOrWhiteSpace(title) && TitleEdit(id) == edit && !RenamePending(id)
                ? title : current.Title;
            var updated = current with
            {
                Recap = recap, Title = newTitle, LastActivity = ChatActivity.Latest(current.LastActivity, lastActivity),
                Archived = !ArchiveLocked(id, archiveEdit) ? archived ?? current.Archived : current.Archived
            };
            if (updated == current) return;
            if (updated.Archived != current.Archived) MarkArchiveEdit(id);
            MarkMetadataWrite(id);
            var titleChanged = current.Title != newTitle;
            history = history.Select(c => c.Id == id ? updated : c).ToArray();
            // A recap refresh must not go through the selection setter or reload the transcript.
            var selectionUpdated = selected?.Id == id;
            if (selectionUpdated) selected = updated;
            Changed(nameof(Chats));
            Changed(nameof(Sidebar));
            if (selectionUpdated)
            {
                Changed(nameof(Selected));
                if (titleChanged) Changed(nameof(Title));
                RecapChanged();
            }
        }
        finally { ForgetRecapRequest(id, request); }

        bool IsCurrent() => !token.IsCancellationRequested && inventoryVersion == version &&
            ReferenceEquals(agent, service) && Owns(id) && recapRequests.GetValueOrDefault(id) == request;
    }
}
