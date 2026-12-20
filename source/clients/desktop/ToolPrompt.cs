using Grpc.Core;

namespace Cercano.Desktop;

public interface IPromptSession
{
    Task<bool> DecideAsync(string chat, string tool, string prompt, bool allow, CancellationToken token);
}

public sealed partial class AgentSession : IPromptSession
{
    public async Task<bool> DecideAsync(string chat, string tool, string prompt, bool allow, CancellationToken token)
    {
        if (viewer || (pin != null && pin.Conversation != chat))
            throw new InvalidOperationException("Not the initiating conversation.");
        ArgumentException.ThrowIfNullOrWhiteSpace(chat);
        ArgumentException.ThrowIfNullOrWhiteSpace(tool);
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        var result = await client.DecideToolPromptAsync(new()
        {
            ConversationId = chat, ToolUseId = tool, InputRequestId = prompt, Allow = allow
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
    private readonly Dictionary<string, ToolPrompt> prompts = new();
    public ToolPrompt? CurrentPrompt => selected == null ? null : prompts.GetValueOrDefault(selected.Id);

    private void RequestPermission(string chat, ITurnSession sender, Agent.PermissionRequired request,
        TranscriptRows rows, CancellationToken token)
    {
        var tool = request.ToolUseId;
        var id = request.InputRequestId;
        if (Viewing || request.BackgroundTurn || !request.SupportsExactDecision ||
            sender is not IPromptSession session || string.IsNullOrWhiteSpace(tool) ||
            string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(request.ToolName)) return;
        var risk = request.Destructive ? "Destructive action · " : "";
        var details = string.IsNullOrEmpty(request.Disclosure) ? request.ArgsJson : request.Disclosure + "\n" + request.ArgsJson;
        prompts[chat] = new($"{risk}Allow {request.ToolName} once?", details, Decide);
        Changed(nameof(CurrentPrompt));

        async Task Decide(ToolPrompt shown, bool allow)
        {
            if (Viewing || !ReferenceEquals(sender, agent) || !ReferenceEquals(CurrentPrompt, shown) ||
                token.IsCancellationRequested || !Owns(chat)) return;
            prompts.Remove(chat);
            Changed(nameof(CurrentPrompt));
            string outcome;
            try
            {
                var ok = await session.DecideAsync(chat, tool, id, allow, token);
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
