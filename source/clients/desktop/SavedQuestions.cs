using Grpc.Core;

namespace Cercano.Desktop;

public sealed partial class AgentSession
{
    /// Reads another chat's open questions without attaching to it or taking control.
    /// Null when this agent cannot provide them.
    internal async Task<Agent.InputRequest[]?> ReadSavedQuestionsAsync(string id, CancellationToken token)
    {
        if (viewer || pin?.Conversation == id) return null;
        try
        {
            using var call = client.GetPendingQuestionsAsync(new() { ConversationId = id },
                deadline: DateTime.UtcNow.AddSeconds(5), cancellationToken: token);
            var state = await call.ResponseAsync;
            if (!state.Snapshot || !string.Equals(state.ConversationId, id, StringComparison.Ordinal))
                throw new InvalidDataException("Pending questions do not match the requested chat.");
            return state.Opened.Where(q => q.Kind == "prose" && q.Id.Length != 0 &&
                !string.IsNullOrWhiteSpace(q.Question)).ToArray();
        }
        // An older agent, or a chat whose questions another host holds.
        catch (RpcException error) when (error.StatusCode is StatusCode.Unimplemented or StatusCode.FailedPrecondition)
        {
            return null;
        }
    }
}

public sealed partial class WorkspaceViewModel
{
    // Runs only after the full history loads. Once this window controls the chat,
    // its attachment snapshot is the source of questions, on a new set of rows.
    private async Task ShowSavedQuestionsAsync(IAgentSession source, string id, TranscriptRows rows)
    {
        bool IsSaved() => !lifetime.IsCancellationRequested && ReferenceEquals(agent, source) && IsLiveOwner(source) &&
            selected?.Id == id && ReferenceEquals(Transcript, rows) && reading == null &&
            !Owns(id) && !retained.ContainsKey(id) && !active.ContainsKey(id);
        if (source is not AgentSession session || !IsSaved()) return;
        try
        {
            var open = await session.ReadSavedQuestionsAsync(id, lifetime);
            if (open != null && IsSaved()) ShowInputQuestions(rows, open, hasSnapshot: true);
        }
        catch (Exception error) when (error is RpcException or OperationCanceledException or IOException or
            InvalidDataException or InvalidOperationException)
        {
            if (IsSaved() && !ChangingChat) Status = "Could not check this chat for pending questions.";
        }
    }
}
