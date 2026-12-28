using Grpc.Core;
using Wire = global::Agent;

namespace Cercano.Desktop;

public interface IChatArchiveSession
{
    Task<bool> SetChatArchivedAsync(string id, bool archived, CancellationToken token);
}

public sealed partial class AgentSession : IChatArchiveSession
{
    public async Task<bool> SetChatArchivedAsync(string id, bool archived, CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException("Read-only viewer.");
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        token.ThrowIfCancellationRequested();
        var request = new Wire.SetConversationArchivedRequest { ConversationId = id, Archived = archived };
        var deadline = DateTime.UtcNow.AddSeconds(15);
        try
        {
            if (pin != null && id != pin.Conversation)
                return await MutateOtherPinnedChatAsync(pin, id, SetArchived, token).ConfigureAwait(false);
            return await SetArchived(client, token).ConfigureAwait(false);
        }
        catch (RpcException)
        {
            token.ThrowIfCancellationRequested();
            return false; // Never surface agent-supplied status details.
        }

        async Task<bool> SetArchived(Wire.Agent.AgentClient target, CancellationToken cancellation)
        {
            using var call = target.SetConversationArchivedAsync(request, deadline: deadline, cancellationToken: cancellation);
            return (await call.ResponseAsync.ConfigureAwait(false)).Ok;
        }
    }
}

public sealed partial class WorkspaceViewModel
{
    private const string ArchiveBusy = "A chat archive change is already in progress.";
    private const string ArchiveNotConfirmed = "Could not confirm the chat archive change. Refresh before trying again.";
    private const string ArchiveStale = "The chat connection changed before the archive change finished. Refresh to check its state.";
    private int changingArchive;
    private (string Id, long Version)? pendingArchive;
    private readonly Dictionary<string, long> archiveEdits = new();

    private long ArchiveEdit(string id) => archiveEdits.GetValueOrDefault(id);
    private void MarkArchiveEdit(string id) => archiveEdits[id] = ArchiveEdit(id) + 1;

    // Preserve the current flag during the RPC and reject stale reads on either side of it.
    private bool ArchiveLocked(string id, long edit) => ArchiveEdit(id) != edit ||
        (pendingArchive is { } pending && pending.Id == id && pending.Version == inventoryVersion);

    /// <summary>Sets the archive flag only after the agent confirms the change.</summary>
    public async Task<bool> SetChatArchivedAsync(ChatSummary chat, bool archived)
    {
        if (Interlocked.CompareExchange(ref changingArchive, 1, 0) != 0)
        {
            Status = ArchiveBusy;
            return false;
        }
        try
        {
            if (Viewing)
            {
                Status = "Read-only viewers cannot archive or restore chats.";
                return false;
            }
            var session = agent;
            var token = lifetime;
            var version = inventoryVersion;
            if (session is not IChatArchiveSession service || token.IsCancellationRequested)
            {
                Status = "Changing chat archive state is unavailable.";
                return false;
            }
            var current = history.FirstOrDefault(c => c.Id == chat.Id);
            if (current == null)
            {
                Status = "That chat is no longer in the list.";
                return false;
            }
            MarkArchiveEdit(current.Id);
            pendingArchive = (current.Id, version);
            bool confirmed;
            try { confirmed = await service.SetChatArchivedAsync(current.Id, archived, token); }
            catch (Exception error) when (error is RpcException or OperationCanceledException or IOException or InvalidOperationException)
            {
                confirmed = false;
            }

            if (!ReferenceEquals(agent, session) || lifetime != token || inventoryVersion != version || Viewing || token.IsCancellationRequested)
            {
                if (!lifetime.IsCancellationRequested) Status = ArchiveStale;
                return false;
            }
            if (!confirmed)
            {
                Status = ArchiveNotConfirmed;
                return false;
            }

            var latest = history.FirstOrDefault(c => c.Id == current.Id);
            if (latest != null && latest.Archived != archived)
            {
                // Merge only this flag into the latest metadata, and do not reload the selection.
                var updated = latest with { Archived = archived };
                history = history.Select(c => c.Id == updated.Id ? updated : c).ToArray();
                var selectionUpdated = selected?.Id == updated.Id;
                if (selectionUpdated) selected = updated;
                Changed(nameof(Chats));
                Changed(nameof(Sidebar));
                if (selectionUpdated) Changed(nameof(Selected));
            }
            if (Status is ArchiveBusy or ArchiveNotConfirmed or ArchiveStale)
                Status = archived ? "Chat archived." : "Chat restored.";
            return true;
        }
        finally
        {
            if (pendingArchive is { } pending)
            {
                if (pending.Version == inventoryVersion) MarkArchiveEdit(pending.Id);
                pendingArchive = null;
            }
            Volatile.Write(ref changingArchive, 0);
        }
    }
}
