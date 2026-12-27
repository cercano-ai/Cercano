using System.Runtime.CompilerServices;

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
