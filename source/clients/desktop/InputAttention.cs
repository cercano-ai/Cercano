namespace Cercano.Desktop;

public sealed partial class WorkspaceViewModel
{
    private HashSet<string> inputAttention = new(StringComparer.Ordinal);

    public bool HasPendingInput => inputAttention.Count != 0;
    public bool NeedsInput(string chatId) => inputAttention.Contains(chatId);

    private void RefreshInputAttention()
    {
        SyncWatchedRequests();
        var next = new HashSet<string>(StringComparer.Ordinal);
        if (!lifetime.IsCancellationRequested)
        {
            // Pinned attachments use structured snapshots, not duplicate stream
            // approvals that may arrive after an input request already closed.
            void Include(IAgentSession? owner)
            {
                if (owner is AgentSession { PinnedConversation: { } chat } session &&
                    !session.Closing.IsCancellationRequested && OwnsTurn(chat, session) &&
                    session.InputQuestions().RequestIds.Length != 0) next.Add(chat);
            }
            Include(agent);
            foreach (var session in retained.Values) Include(session);
            foreach (var (chat, approval) in prompts)
                if (approval.Sender is not AgentSession { PinnedConversation: not null } &&
                    approval.Sender is not AgentSession { Closing.IsCancellationRequested: true } &&
                    !approval.Stop.IsCancellationRequested && OwnsTurn(chat, approval.Sender)) next.Add(chat);
            // Unlike approvals, a recorded blocker outlives its turn until the user replies.
            foreach (var (chat, pause) in pauses)
                if (IsPaused(chat, pause)) next.Add(chat);
            next.UnionWith(listedPauses);
            // A plan running in its own chat, which this window only watches.
            foreach (var run in executions)
                if (ExecutionNeedsInput(run)) next.Add(run.Child!);
        }
        // Publish changes to the set of chats, not just false/true transitions.
        if (inputAttention.SetEquals(next)) return;
        inputAttention = next;
        Changed(nameof(HasPendingInput));
    }
}
