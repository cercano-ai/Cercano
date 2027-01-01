using Google.Protobuf;
using Grpc.Core;

namespace Cercano.Desktop;

// Requests that no reply in this window carries: those of a plan running in its own chat, and those of helpers
// working for it. They come from the chat's own attachment, so a reconnect shows whatever is still waiting.
public sealed partial class WorkspaceViewModel
{
    private sealed class WatchedRequest(Agent.InputRequest request, AgentSession sender)
    {
        public Agent.InputRequest Request => request;
        public AgentSession Sender => sender;
        public ToolPrompt Prompt { get; set; } = null!;
        public bool Answered { get; set; }
    }

    private Dictionary<string, WatchedRequest[]> watched = new(StringComparer.Ordinal); // by chat

    private void SyncWatchedRequests()
    {
        var next = new Dictionary<string, WatchedRequest[]>(StringComparer.Ordinal);
        void Read(IAgentSession? owner)
        {
            if (Viewing || lifetime.IsCancellationRequested || owner is not AgentSession { PinnedConversation: { } chat } session ||
                !OwnsTurn(chat, session)) return;
            var known = watched.GetValueOrDefault(chat, []);
            var open = session.OpenPermissions().Where(r => Watches(chat, r)).Select(r =>
                known.FirstOrDefault(w => ReferenceEquals(w.Request, r) && ReferenceEquals(w.Sender, session)) ?? Watch(chat, r, session)).ToArray();
            if (open.Length != 0) next[chat] = open;
        }
        Read(agent);
        foreach (var session in retained.Values) Read(session);

        var changed = false;
        foreach (var chat in watched.Keys.Union(next.Keys).ToArray())
        {
            var waiting = next.GetValueOrDefault(chat, []).Where(w => !w.Answered).ToArray();
            var shown = prompts.GetValueOrDefault(chat)?.Prompt;
            if (shown != null && waiting.All(w => w.Prompt != shown) && watched.GetValueOrDefault(chat, []).Any(w => w.Prompt == shown))
            {
                prompts.Remove(chat);
                (shown, changed) = (null, true);
            }
            // One at a time; the next appears once this one is answered or withdrawn.
            if (shown == null && waiting.Length != 0)
            {
                prompts[chat] = new(waiting[0].Prompt, waiting[0].Sender, waiting[0].Sender.Closing);
                changed = true;
                if (!inputAttention.Contains(chat)) Alerts?.Pending();
            }
        }
        watched = next;
        if (!changed) return;
        UpdateActions();
        Changed(nameof(CurrentExecution));
    }

    private bool Watches(string chat, Agent.InputRequest opened)
    {
        if (opened.DecisionConversationId != chat || opened.Permission is not { } request || request.InputRequestId != opened.Id ||
            string.IsNullOrWhiteSpace(request.ToolUseId) || string.IsNullOrWhiteSpace(request.ToolName)) return false;
        // A reply this window started asks through its own stream. Its helpers do not.
        return FromHelper(chat, opened) || !active.ContainsKey(chat) && executions.Any(e => e.Child == chat);
    }

    private static bool FromHelper(string chat, Agent.InputRequest opened) =>
        opened.OriginConversationId.Length != 0 && opened.OriginConversationId != chat;

    private WatchedRequest Watch(string chat, Agent.InputRequest opened, AgentSession sender)
    {
        var entry = new WatchedRequest(opened, sender);
        entry.Prompt = ToolPrompt.FromRequest(opened.Permission, (_, allow) => DecideWatched(chat, entry, allow));
        if (FromHelper(chat, opened)) entry.Prompt.Asker = ToolPrompt.DescribeHelper(opened.Source);
        return entry;
    }

    private bool CanAnswerHere(string chat) =>
        watched.GetValueOrDefault(chat, []).Any(w => !w.Answered && ReferenceEquals(prompts.GetValueOrDefault(chat)?.Prompt, w.Prompt));

    private async Task DecideWatched(string chat, WatchedRequest entry, bool allow)
    {
        if (Viewing || entry.Answered || !ReferenceEquals(CurrentPrompt, entry.Prompt) || !OwnsTurn(chat, entry.Sender)) return;
        entry.Answered = true;
        RefreshInputAttention();
        try
        {
            var ok = await entry.Sender.DecideAsync(chat, entry.Request.Permission.ToolUseId, entry.Request.Id, allow,
                ByteString.Empty, entry.Sender.Closing);
            if (!ok) Status = "This request is no longer pending.";
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.FailedPrecondition)
        {
            Status = "This request is no longer pending.";
        }
        catch (Exception ex) when (ex is RpcException or OperationCanceledException or IOException or InvalidOperationException)
        {
            Status = "Decision not confirmed. It was not sent again.";
        }
    }
}
