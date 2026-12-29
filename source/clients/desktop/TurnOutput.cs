using Wire = global::Agent;
using Payload = global::Agent.StreamProcessResponse.PayloadOneofCase;

namespace Cercano.Desktop;

/// <summary>Projects one ordered request stream onto UI-thread transcript rows.</summary>
public sealed class TurnOutput(TranscriptRows rows)
{
    private readonly Dictionary<string, TranscriptRow> tools = new(StringComparer.Ordinal);
    private TranscriptRow? assistant;
    private readonly HashSet<TranscriptRow> announced = [];

    public bool Completed { get; private set; }

    /// Raised once per assistant reply row this stream created, when that row stops
    /// streaming (a tool starts, the final response arrives, or the stream ends).
    /// Never raised for history rows, user rows, or redraws of a finished row.
    internal event Action<TranscriptRow>? AssistantCompleted;

    /// True while the only tools in flight are task_wait polls (terminal waitBlockedOnly):
    /// the delegated work runs independently, so steering cancels only the foreground wait.
    // Trailing working line inputs (chat_view.go hasInProgressTool / streamingTextEntry).
    internal int RunningTools => tools.Count;
    internal bool StreamingText => assistant is { IsStreaming: true };

    internal bool WaitBlockedOnly => tools.Count != 0 && tools.Values.All(t => t.Text == "task_wait");

    public void Apply(Wire.StreamProcessResponse message) => Apply(message, nativeApproval: false);

    internal void Apply(Wire.StreamProcessResponse message, bool nativeApproval)
    {
        switch (message.PayloadCase)
        {
            case Payload.RouteSelected:
                Completed = false;
                break;
            case Payload.TokenDelta when message.TokenDelta.Content.Length != 0:
                Completed = false;
                if (assistant is { IsStreaming: true })
                    rows.AppendDelta(assistant.Id, message.TokenDelta.Content);
                else
                    assistant = Append(TranscriptKind.Assistant, message.TokenDelta.Content, streaming: true);
                break;
            case Payload.ToolUseStart:
                BeginTool(message.ToolUseStart.ToolUseId, message.ToolUseStart.ToolName);
                break;
            case Payload.ToolExecStart:
                BeginTool(message.ToolExecStart.ToolUseId);
                break;
            case Payload.ToolExecComplete:
                CompleteTool(message.ToolExecComplete);
                break;
            case Payload.Progress:
                // The host can send a pause notice *after* its last FinalResponse.
                // Progress alone does not establish that another response began.
                if (message.Progress.Kind == Wire.ProgressKind.Unspecified)
                    AppendIfPresent(TranscriptKind.Info, message.Progress.Message);
                break;
            case Payload.PermissionRequired:
                Completed = false;
                if (nativeApproval)
                {
                    // The review replaces the pending call and warning, not its eventual result.
                    var request = message.PermissionRequired;
                    BeginTool(request.ToolUseId, request.ToolName);
                    rows.MarkApprovalCall(tools[request.ToolUseId]);
                    break;
                }
                Append(TranscriptKind.Warning, message.PermissionRequired.SupportsExactDecision
                    ? "Tool permission requested." : "Tool permission is required. This client cannot respond to permission requests.");
                break;
            case Payload.AuthenticationRequired when !message.AuthenticationRequired.Resolved:
                Completed = false;
                Append(TranscriptKind.Warning, "Authentication is required. This client cannot respond to authentication requests.");
                break;
            case Payload.FinalResponse:
                CompleteResponse(message.FinalResponse);
                break;
        }
    }

    public void Finish()
    {
        SealAssistant();
        assistant = null;
        foreach (var tool in tools.Values)
            rows.Complete(tool.Id);
        tools.Clear();
    }

    private void CompleteResponse(Wire.ProcessRequestResponse response)
    {
        if (assistant is { IsStreaming: true })
        {
            // The final payload normally repeats the streamed answer. If it
            // extends that answer, append only the part we have not received.
            var streamed = assistant.Text;
            if (response.Output.StartsWith(streamed, StringComparison.Ordinal))
                rows.AppendDelta(assistant.Id, response.Output[streamed.Length..], complete: true);
        }
        else if (response.Output != assistant?.Text)
        {
            // A tool can close the preamble; the post-tool answer may arrive
            // only in the final payload, or may repeat text already shown.
            if (response.Output.Length != 0) Announce(Append(TranscriptKind.Assistant, response.Output));
        }

        Finish();
        AppendIfPresent(TranscriptKind.Error, response.ValidationErrors);
        AppendIfPresent(TranscriptKind.Info, response.Notice);
        Completed = true;
    }

    private void BeginTool(string id, string name = "")
    {
        Completed = false;
        if (!tools.ContainsKey(id))
        {
            SealAssistant();
            tools.Add(id, Append(TranscriptKind.Tool, name.Length == 0 ? "Tool" : name, streaming: true));
            tools[id].ToolUseId = id;
        }
    }

    private void CompleteTool(Wire.ToolExecComplete result)
    {
        Completed = false;
        tools.Remove(result.ToolUseId, out var tool);
        if (result.IsError)
        {
            // Summary can contain raw result text. Keep the outcome on its call;
            // full details remain behind the existing owner-only tool detail action.
            if (tool is not null)
            {
                tool.DetailIsError = true;
                rows.Complete(tool.Id);
            }
            else
            {
                SealAssistant();
                rows.Append(new($"live:{Guid.NewGuid():N}", TranscriptKind.Tool, "Tool")
                {
                    DetailIsError = true,
                    ToolUseId = result.ToolUseId.Length == 0 ? null : result.ToolUseId
                });
            }
            return;
        }

        var summary = result.Summary.Length == 0 ? result.Detail : result.Summary;
        if (summary.Length == 0) summary = "Completed";
        if (tool is not null)
        {
            rows.AppendDelta(tool.Id, $": {summary}", complete: true);
        }
        else
        {
            Append(TranscriptKind.Tool, $"Tool: {summary}");
        }
    }

    private void SealAssistant()
    {
        if (assistant is not { } row) return;
        if (row.IsStreaming) rows.Complete(row.Id);
        Announce(row);
    }

    private void Announce(TranscriptRow row)
    {
        if (announced.Add(row)) AssistantCompleted?.Invoke(row);
    }

    private void AppendIfPresent(TranscriptKind kind, string text)
    {
        // Host completion wakes never render as Info cards.
        if (kind == TranscriptKind.Info && text.Length != 0) text = HostEnvelope.Visible(text) ?? "";
        if (text.Length != 0)
            Append(kind, text);
    }

    private TranscriptRow Append(TranscriptKind kind, string text, bool streaming = false)
    {
        var row = new TranscriptRow($"live:{Guid.NewGuid():N}", kind, text, streaming);
        rows.Append(row);
        return row;
    }
}
