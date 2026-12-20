using Grpc.Core;

namespace Cercano.Desktop;

public interface IChatRenameSession
{
    Task<bool> RenameAsync(string id, string title, CancellationToken token);
}

public sealed partial class AgentSession : IChatRenameSession
{
    public async Task<bool> RenameAsync(string id, string title, CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException("Read-only viewer.");
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        token.ThrowIfCancellationRequested();
        try
        {
            using var call = client.RenameConversationAsync(new() { ConversationId = id, Title = title.Trim() },
                deadline: DateTime.UtcNow.AddSeconds(15), cancellationToken: token);
            return (await call.ResponseAsync.ConfigureAwait(false)).Ok;
        }
        catch (RpcException)
        {
            token.ThrowIfCancellationRequested();
            // Never expose agent-supplied status details to the UI.
            return false;
        }
    }
}

public sealed partial class WorkspaceViewModel
{
    private const string RenameNotConfirmed = "Could not confirm the chat rename.";
    private int renaming;

    /// <summary>Returns true when the title is confirmed or already current.</summary>
    public async Task<bool> RenameAsync(ChatSummary chat, string title)
    {
        if (Interlocked.CompareExchange(ref renaming, 1, 0) != 0) return false;
        try
        {
            if (Viewing)
            {
                Status = "Read-only viewers cannot rename chats.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(title))
            {
                Status = "Enter a chat title.";
                return false;
            }

            var session = agent;
            var token = lifetime;
            if (session is not IChatRenameSession service || token.IsCancellationRequested)
            {
                Status = "Chat renaming is unavailable.";
                return false;
            }
            var current = history.FirstOrDefault(c => c.Id == chat.Id);
            if (current == null) return false;
            title = title.Trim();
            if (current.Title == title) return true;

            bool confirmed;
            try
            {
                confirmed = await service.RenameAsync(current.Id, title, token);
            }
            catch (Exception ex) when (ex is RpcException or OperationCanceledException or IOException or InvalidOperationException)
            {
                confirmed = false;
            }

            if (agent != session || lifetime != token || token.IsCancellationRequested) return false;
            if (!confirmed)
            {
                Status = RenameNotConfirmed;
                return false;
            }

            // Use the current inventory and selection: either can change while the RPC is pending.
            var latest = history.FirstOrDefault(c => c.Id == current.Id);
            if (latest == null) return true;
            var renamed = latest with { Title = title };
            history = history.Select(c => c.Id == renamed.Id ? renamed : c).ToArray();
            var selectionRenamed = selected?.Id == renamed.Id;
            // The Selected setter would cancel and reload history for a title-only change.
            if (selectionRenamed) selected = renamed;
            Changed(nameof(Chats));
            Changed(nameof(Sidebar));
            if (selectionRenamed)
            {
                Changed(nameof(Selected));
                Changed(nameof(Title));
            }
            if (Status == RenameNotConfirmed) Status = "Chat renamed.";
            return true;
        }
        finally { Volatile.Write(ref renaming, 0); }
    }
}
