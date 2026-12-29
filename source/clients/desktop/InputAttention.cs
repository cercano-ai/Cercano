namespace Cercano.Desktop;

public sealed partial class WorkspaceViewModel
{
    private HashSet<string> inputAttention = new(StringComparer.Ordinal);

    public bool HasPendingInput => inputAttention.Count != 0;
    public bool NeedsInput(string chatId) => inputAttention.Contains(chatId);

    private void RefreshInputAttention(string[]? requestIds = null)
    {
        var next = new HashSet<string>(StringComparer.Ordinal);
        if (!lifetime.IsCancellationRequested)
        {
            if (agent is AgentSession { PinnedConversation: { } attachedChat } attached)
            {
                // The producer opens a structured request before sending the same
                // approval on the initiating stream. For a real pinned attachment,
                // only its snapshot/deltas determine attention, even if that second
                // copy arrives after a close. No closed IDs need to be retained.
                if (!LostControl && !attached.Closing.IsCancellationRequested &&
                    (requestIds ?? attached.InputQuestions().RequestIds).Length != 0)
                    next.Add(attachedChat);
            }
            else if (agent is not AgentSession { Closing.IsCancellationRequested: true })
            {
                // Without the structured attachment, actual interactive prompts
                // on live turns are the source, including in non-selected chats.
                foreach (var (chat, approval) in prompts)
                    if (ReferenceEquals(agent, approval.Sender) && !approval.Stop.IsCancellationRequested && Owns(chat))
                        next.Add(chat);
            }
        }
        // Publish changes to the set of chats, not just false/true transitions.
        if (inputAttention.SetEquals(next)) return;
        inputAttention = next;
        Changed(nameof(HasPendingInput));
    }
}
