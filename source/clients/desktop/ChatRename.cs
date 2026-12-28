using Grpc.Core;
using Grpc.Core.Interceptors;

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
        var request = new global::Agent.RenameConversationRequest { ConversationId = id, Title = title.Trim() };
        var deadline = DateTime.UtcNow.AddSeconds(15);
        try
        {
            if (pin != null && id != pin.Conversation)
                return await MutateOtherPinnedChatAsync(pin, id, Rename, token).ConfigureAwait(false);
            return await Rename(client, token).ConfigureAwait(false);
        }
        catch (RpcException)
        {
            token.ThrowIfCancellationRequested();
            // Never expose agent-supplied status details to the UI.
            return false;
        }

        async Task<bool> Rename(global::Agent.Agent.AgentClient target, CancellationToken cancellation)
        {
            using var call = target.RenameConversationAsync(request, deadline: deadline, cancellationToken: cancellation);
            return (await call.ResponseAsync.ConfigureAwait(false)).Ok;
        }
    }

    private async Task<bool> MutateOtherPinnedChatAsync(PinnedHost owner, string id,
        Func<global::Agent.Agent.AgentClient, CancellationToken, Task<bool>> mutate, CancellationToken token)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        budget.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            // Dispose can synchronously wait for this gate on the UI thread.
            await transportGate.WaitAsync(budget.Token).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            try
            {
                if (releaseStarted) return false;
                var control = new global::Agent.Agent.AgentClient(CurrentTransport.Channel.Intercept(_ => owner.Authentication));
                var target = await owner.AcquireConversationAsync(control, id, budget.Token).ConfigureAwait(false);
                // Chat mutations admit their own foreground work. No interactive attachment, takeover,
                // or release: the broker may have returned an already-retained owner.
                using var transport = CreateTransport(target.Address, target.Headers, isolated);
                await CheckCredentialIsolationAsync(transport, isolated, budget.Token).ConfigureAwait(false);
                return await mutate(transport.Client, budget.Token).ConfigureAwait(false);
            }
            finally { transportGate.Release(); }
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !token.IsCancellationRequested) { return false; }
        catch (InvalidOperationException)
        {
            token.ThrowIfCancellationRequested();
            // Invalid broker receipt, credential policy, or a closing transport.
            return false;
        }
    }
}

public sealed partial class WorkspaceViewModel
{
    private const string RenameNotConfirmed = "Could not confirm the chat rename.";
    internal const string RenameBusy = "A chat rename is already in progress.";
    internal const string RenameMissing = "That chat is no longer in the list.";
    internal const string RenameStale = "The chat list changed before the rename finished. Check the title and try again.";
    private int renaming;
    private string? renamingId;
    // Bumped when a manual rename starts and when it finishes, so a recap read issued
    // earlier can never put an older (auto) title back over a newer manual one.
    private readonly Dictionary<string, long> titleEdits = new();

    /// <summary>The chat's current title, or null when it is no longer listed.</summary>
    internal string? CurrentTitle(string id) => history.FirstOrDefault(c => c.Id == id)?.Title;

    internal long TitleEdit(string id) => titleEdits.GetValueOrDefault(id);

    /// <summary>True while a manual rename of this chat is waiting for the agent.</summary>
    internal bool RenamePending(string id) => Volatile.Read(ref renamingId) == id;

    private void MarkTitleEdit(string id) => titleEdits[id] = titleEdits.GetValueOrDefault(id) + 1;

    /// <summary>Returns true when the title is confirmed or already current.</summary>
    public async Task<bool> RenameAsync(ChatSummary chat, string title)
    {
        if (Interlocked.CompareExchange(ref renaming, 1, 0) != 0)
        {
            Status = RenameBusy;
            return false;
        }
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
            if (current == null)
            {
                Status = RenameMissing;
                return false;
            }
            title = title.Trim();
            if (current.Title == title) return true;

            MarkTitleEdit(current.Id);
            renamingId = current.Id;
            bool confirmed;
            try
            {
                confirmed = await service.RenameAsync(current.Id, title, token);
            }
            catch (Exception ex) when (ex is RpcException or OperationCanceledException or IOException or InvalidOperationException)
            {
                confirmed = false;
            }

            if (agent != session || lifetime != token || token.IsCancellationRequested)
            {
                // A closing window has nothing to report to.
                if (!lifetime.IsCancellationRequested) Status = RenameStale;
                return false;
            }
            if (!confirmed)
            {
                Status = RenameNotConfirmed;
                return false;
            }

            // Use the current inventory and selection: either can change while the RPC is pending.
            var latest = history.FirstOrDefault(c => c.Id == current.Id);
            if (latest == null) return true;
            MarkTitleEdit(current.Id);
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
            if (Status is RenameNotConfirmed or RenameBusy or RenameMissing or RenameStale) Status = "Chat renamed.";
            return true;
        }
        finally
        {
            renamingId = null;
            Volatile.Write(ref renaming, 0);
        }
    }
}
