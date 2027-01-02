namespace Cercano.Desktop;

public sealed partial class WorkspaceViewModel
{
    private HashSet<string> inputAttention = new(StringComparer.Ordinal);
    private Dictionary<string, string> inputKinds = new(StringComparer.Ordinal); // what each of those chats waits for

    public bool HasPendingInput => inputAttention.Count != 0;
    public bool NeedsInput(string chatId) => inputAttention.Contains(chatId);

    private void RefreshInputAttention()
    {
        EndMutesOfAnsweredRequests(); // first: a request that is now shown may alert
        SyncWatchedRequests();
        var next = new HashSet<string>(StringComparer.Ordinal);
        var kinds = new Dictionary<string, string>(StringComparer.Ordinal);
        void Add(string chat, string kind)
        {
            if (next.Add(chat) || InputKindRank(kind) < InputKindRank(kinds[chat])) kinds[chat] = kind;
        }
        if (!lifetime.IsCancellationRequested)
        {
            // Pinned attachments use structured snapshots, not duplicate stream
            // approvals that may arrive after an input request already closed.
            void Include(IAgentSession? owner)
            {
                if (owner is AgentSession { PinnedConversation: { } chat } session &&
                    !session.Closing.IsCancellationRequested && OwnsTurn(chat, session) &&
                    session.InputQuestions().RequestIds.Length != 0)
                    foreach (var kind in session.InputRequestKinds().DefaultIfEmpty("")) Add(chat, kind);
            }
            Include(agent);
            foreach (var session in retained.Values) Include(session);
            foreach (var (chat, approval) in prompts)
                if (approval.Sender is not AgentSession { PinnedConversation: not null } &&
                    approval.Sender is not AgentSession { Closing.IsCancellationRequested: true } &&
                    !approval.Stop.IsCancellationRequested && OwnsTurn(chat, approval.Sender)) Add(chat, "permission");
            // Unlike approvals, a recorded blocker outlives its turn until the user replies.
            foreach (var (chat, pause) in pauses)
                if (IsPaused(chat, pause)) Add(chat, PausedKind);
            foreach (var chat in listedPauses) Add(chat, PausedKind);
            // A plan running in its own chat, which this window only watches.
            foreach (var run in executions)
                if (ExecutionNeedsInput(run))
                    foreach (var kind in run.RequestKinds.DefaultIfEmpty(PausedKind)) Add(run.Child!, kind);
        }
        next.ExceptWith(muted.Keys);
        inputKinds = kinds;
        // Publish changes to the set of chats, not just false/true transitions.
        if (inputAttention.SetEquals(next))
        {
            SyncWaitingChats(); // a different request may be waiting in the same chat
            return;
        }
        inputAttention = next;
        Changed(nameof(HasPendingInput));
        Changed(nameof(Sidebar)); // waiting chats move between the list and the section above it
    }
}
