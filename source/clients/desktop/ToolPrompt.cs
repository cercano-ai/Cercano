using Google.Protobuf;
using Grpc.Core;

namespace Cercano.Desktop;

public interface IPromptSession
{
    Task<bool> DecideAsync(string chat, string tool, string prompt, bool allow, ByteString proof, CancellationToken token);
}

public sealed partial class AgentSession : IPromptSession
{
    public async Task<bool> DecideAsync(string chat, string tool, string prompt, bool allow, ByteString proof, CancellationToken token)
    {
        if (viewer || (pin != null && pin.Conversation != chat))
            throw new InvalidOperationException("Not the initiating conversation.");
        ArgumentException.ThrowIfNullOrWhiteSpace(chat);
        ArgumentException.ThrowIfNullOrWhiteSpace(tool);
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        if (pin == null && proof.Length != 32)
            throw new InvalidOperationException("Missing initiating stream proof.");
        var result = await client.DecideToolPromptAsync(new()
        {
            ConversationId = chat, ToolUseId = tool, InputRequestId = prompt, Allow = allow, DecisionProof = proof
        }, deadline: DateTime.UtcNow.AddSeconds(10), cancellationToken: token);
        return result.Ok;
    }
}

// The command captures the rendered request, never a mutable 'current request' ID.
public sealed class ToolPrompt(string heading, string details, Func<ToolPrompt, bool, Task> decide)
{
    public string Heading => heading;
    public string Details => details;
    public Task AllowOnce() => decide(this, true);
    public Task Deny() => decide(this, false);
}

public sealed partial class WorkspaceViewModel
{
    private sealed record PendingApproval(ToolPrompt Prompt, ITurnSession Sender, CancellationToken Stop);
    private readonly Dictionary<string, PendingApproval> prompts = new();
    public ToolPrompt? CurrentPrompt => !MainVisible || selected == null ? null : prompts.GetValueOrDefault(selected.Id)?.Prompt;

    private void RequestPermission(string chat, ITurnSession sender, Agent.PermissionRequired request,
        TranscriptRows rows, CancellationToken token)
    {
        var tool = request.ToolUseId;
        var id = request.InputRequestId;
        if (Viewing || request.BackgroundTurn || !request.SupportsExactDecision ||
            sender is not IPromptSession session || string.IsNullOrWhiteSpace(tool) ||
            string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(request.ToolName)) return;
        // Capture the immutable value, not the mutable wire message. Never display or save it.
        var proof = request.DecisionProof;
        if (sender.PinnedConversation == null && proof.Length != 32)
        {
            rows.Append(new(Guid.NewGuid().ToString(), TranscriptKind.Warning,
                "This agent cannot verify the initiating client. Desktop approval is unavailable."));
            return;
        }
        var risk = request.Destructive ? "Destructive action · " : "";
        var details = string.IsNullOrEmpty(request.Disclosure) ? request.ArgsJson : request.Disclosure + "\n" + request.ArgsJson;
        prompts[chat] = new(new($"{risk}Allow {request.ToolName} once?", details, Decide), sender, token);
        RefreshInputAttention();
        UpdateActions();
        Alerts?.Pending();

        async Task Decide(ToolPrompt shown, bool allow)
        {
            if (Viewing || !ReferenceEquals(sender, agent) || !ReferenceEquals(CurrentPrompt, shown) ||
                token.IsCancellationRequested || !Owns(chat)) return;
            prompts.Remove(chat);
            RefreshInputAttention();
            UpdateActions();
            string outcome;
            try
            {
                var ok = await session.DecideAsync(chat, tool, id, allow, proof, token);
                outcome = ok ? (allow ? "Allowed once." : "Denied.") : "This request is no longer pending.";
            }
            catch (RpcException ex) when (ex.StatusCode == StatusCode.FailedPrecondition)
            {
                outcome = "This request is no longer pending.";
            }
            catch (Exception ex) when (ex is RpcException or OperationCanceledException or IOException or InvalidOperationException)
            {
                outcome = "Decision not confirmed. It was not sent again.";
            }
            rows.Append(new(Guid.NewGuid().ToString(), TranscriptKind.Info, outcome));
        }
    }
}
