using Grpc.Core;

namespace Cercano.Desktop;

public interface ITaskMessages
{
    Task<Agent.GetTaskMessagesResponse> ReadTaskMessagesAsync(string parent, string task, string child, CancellationToken token);
}

public sealed partial class AgentSession : ITaskMessages
{
    public async Task<Agent.GetTaskMessagesResponse> ReadTaskMessagesAsync(string parent, string task, string child, CancellationToken token)
    {
        if (viewer || pin != null && pin.Conversation != parent) throw new InvalidOperationException();
        ArgumentException.ThrowIfNullOrWhiteSpace(parent);
        ArgumentException.ThrowIfNullOrWhiteSpace(task);
        ArgumentException.ThrowIfNullOrWhiteSpace(child);
        return await client.GetTaskMessagesAsync(new() { ParentId = parent, TaskId = task, ChildId = child },
            deadline: DateTime.UtcNow.AddSeconds(15), cancellationToken: token);
    }
}

public sealed partial class WorkspaceViewModel
{
    private CancellationTokenSource? messageRead;
    private TranscriptRows? messages;
    public TranscriptRows? TaskRows => messages ?? ActiveTask?.Rows;

    public void ShowProgress()
    {
        var previous = messageRead;
        messageRead = null;
        previous?.Cancel();
        messages = null;
        Changed(nameof(TaskRows));
    }

    // Shared by "Saved messages" and restore-time hydration of task tabs.
    internal static void AppendSavedMessages(TranscriptRows rows, Agent.GetTaskMessagesResponse? result)
    {
        if (result == null) return;
        if (result.Truncated) rows.Append(new("limit", TranscriptKind.Info, "Some message content was omitted."));
        foreach (var message in result.Messages)
        {
            if (message == null) continue;
            var kind = message.Role switch
            {
                "user" => TranscriptKind.User,
                "assistant" => TranscriptKind.Assistant,
                "tool" => TranscriptKind.Tool,
                _ => (TranscriptKind?)null
            };
            if (kind.HasValue && message.Text.Length != 0) rows.Append(new($"saved:{rows.Count}", kind.Value, message.Text));
        }
    }

    public async Task ShowTaskMessages()
    {
        if (Viewing || ActiveTask is not { } tab || selected is not { } parent || agent is not ITaskMessages service ||
            messageRead != null || lifetime.IsCancellationRequested || string.IsNullOrWhiteSpace(tab.Child) ||
            !tab.HasTask) return; // a restored non-task child already shows its saved transcript
        using var read = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        messageRead = read;
        var rows = NewTaskRows();
        rows.Append(new("loading", TranscriptKind.Info, "Loading saved messages…"));
        messages = rows;
        Changed(nameof(TaskRows));
        rows = NewTaskRows();
        try
        {
            var result = await service.ReadTaskMessagesAsync(parent.Id, tab.Id, tab.Child, read.Token);
            AppendSavedMessages(rows, result);
            if (rows.Count == 0) rows.Append(new("empty", TranscriptKind.Info, "No saved messages yet."));
        }
        catch (Exception e) when (e is RpcException or IOException or OperationCanceledException or InvalidOperationException)
        {
            rows.Append(new("error", TranscriptKind.Warning, e is RpcException { StatusCode: StatusCode.Unimplemented }
                ? "This agent supports task progress only." : "Could not read saved task messages."));
        }
        finally
        {
            if (messageRead == read) messageRead = null;
        }
        if (read.IsCancellationRequested || ActiveTask != tab || selected?.Id != parent.Id || agent != service) return;
        messages = rows;
        Changed(nameof(TaskRows));
    }
}
