using Grpc.Core;

namespace Cercano.Desktop;

public interface IChatRecapSession
{
    Task<string?> ReadRecapAsync(string id, CancellationToken token);
}

public sealed partial class AgentSession : IChatRecapSession
{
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

    private void ForgetRecapRequest(string id, object request)
    {
        if (recapRequests.GetValueOrDefault(id) == request) recapRequests.Remove(id);
    }

    private async Task RefreshRecapAsync(ITurnSession service, string id, object request,
        long version, CancellationToken token)
    {
        try
        {
            if (service is not IChatRecapSession recapService || !IsCurrent()) return;
            string? recap;
            try { recap = await recapService.ReadRecapAsync(id, token); }
            catch (Exception ex) when (ex is RpcException or OperationCanceledException or IOException or InvalidOperationException)
            {
                // This is best effort. Keep the last known recap and the turn status.
                return;
            }

            if (recap == null || !IsCurrent()) return;
            var current = history.FirstOrDefault(c => c.Id == id);
            if (current == null || current.Recap == recap) return;
            history = history.Select(c => c.Id == id ? c with { Recap = recap } : c).ToArray();
            // A recap refresh must not go through the selection setter or reload the transcript.
            var selectionUpdated = selected?.Id == id;
            if (selectionUpdated) selected = selected! with { Recap = recap };
            Changed(nameof(Chats));
            Changed(nameof(Sidebar));
            if (selectionUpdated)
            {
                Changed(nameof(Selected));
                RecapChanged();
            }
        }
        finally { ForgetRecapRequest(id, request); }

        bool IsCurrent() => !token.IsCancellationRequested && inventoryVersion == version &&
            ReferenceEquals(agent, service) && Owns(id) && recapRequests.GetValueOrDefault(id) == request;
    }
}
