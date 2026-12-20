using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Cercano.Desktop;

public interface ITaskFeed
{
    IAsyncEnumerable<Agent.TaskSubscriptionEvent> FollowTasksAsync(string parent,
        IReadOnlyDictionary<string, long> cursors, CancellationToken token);
}

public sealed partial class AgentSession : ITaskFeed
{
    public async IAsyncEnumerable<Agent.TaskSubscriptionEvent> FollowTasksAsync(string parent,
        IReadOnlyDictionary<string, long> cursors, [EnumeratorCancellation] CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException("Read-only viewer.");
        ArgumentException.ThrowIfNullOrWhiteSpace(parent);
        if (pin != null && pin.Conversation != parent) throw new InvalidOperationException("Wrong pinned conversation.");
        ArgumentNullException.ThrowIfNull(cursors);
        token.ThrowIfCancellationRequested();

        var request = new Agent.SubscribeTasksRequest { ParentId = parent };
        foreach (var (taskId, sequence) in cursors)
            request.Cursors.Add(new Agent.TaskProgressCursor { TaskId = taskId, Sequence = sequence });

        // The caller controls resumption. Ending this call only ends observation.
        using var call = client.SubscribeTasks(request, cancellationToken: token);
        while (await call.ResponseStream.MoveNext(token).ConfigureAwait(false))
            yield return call.ResponseStream.Current;
    }
}

public static class TaskProgressText
{
    /// <summary>Summarizes the kinds shown in CLI task tabs without copying transcript or tool data.</summary>
    public static string Format(Agent.TaskProgressRecord record) => record.Kind switch
    {
        "dispatch_start" => "Task started.",
        "model_response" => "Model responded.",
        "tool_call" => "Tool called.",
        "tool_result" => FormatToolResult(record.PayloadJson),
        "note" => "Task note recorded.",
        _ => ""
    };

    private static string FormatToolResult(string payload)
    {
        // Even display text can echo credentials. Only read the typed outcome;
        // never copy payload strings (including tool output) into this summary.
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (!root.TryGetProperty("is_error", out var error) || error.ValueKind == JsonValueKind.False)
                    return "Tool completed.";
                if (error.ValueKind == JsonValueKind.True)
                    return "Tool failed.";
            }
        }
        catch (JsonException) { }
        return "Tool result recorded.";
    }
}
