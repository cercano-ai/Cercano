using Grpc.Core;

namespace Cercano.Desktop;

public interface IOwnedTaskStop
{
    Task<Agent.StopOwnedTaskResponse> StopOwnedTaskAsync(Agent.StopOwnedTaskRequest request, CancellationToken token);
}

public sealed partial class AgentSession : IOwnedTaskStop
{
    public async Task<Agent.StopOwnedTaskResponse> StopOwnedTaskAsync(Agent.StopOwnedTaskRequest request, CancellationToken token)
    {
        if (viewer || pin == null || pin.Conversation != request.ParentId)
            throw new InvalidOperationException("An attached owner is required.");
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ParentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.TaskId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ChildId);
        token.ThrowIfCancellationRequested();

        // One call only, even if an error leaves delivery uncertain.
        using var call = client.StopOwnedTaskAsync(request, deadline: DateTime.UtcNow.AddSeconds(15), cancellationToken: token);
        return await call.ResponseAsync.ConfigureAwait(false);
    }
}

internal sealed record TaskStopTarget(string ParentId, string TaskId, string ChildId, int TabNumber);

public sealed partial class WorkspaceViewModel
{
    private readonly Dictionary<(string Parent, string Task, string Child), string> taskStopAttempts = new();
    private (TaskTab Tab, CancellationTokenSource Cancellation)? stopConfirmation;
    private ITaskFeed? liveTaskFeed;

    private bool TaskStopEligible(TaskTab tab) => !Viewing && !lifetime.IsCancellationRequested &&
        ReferenceEquals(ActiveTask, tab) && taskRead is { IsCancellationRequested: false } &&
        ReferenceEquals(agent, liveTaskFeed) && agent is IOwnedTaskStop &&
        selected is { Id: var parent } && parent == OwnerId && tab.StopParent == parent &&
        !taskStopAttempts.ContainsKey((parent, tab.Id, tab.Child));

    public bool CanStopTask => stopConfirmation == null && ActiveTask is { } tab && TaskStopEligible(tab);
    public string? TaskStopStatus => ActiveTask is { } tab && selected is { } parent
        ? taskStopAttempts.GetValueOrDefault((parent.Id, tab.Id, tab.Child)) : null;

    private void RefreshTaskStop()
    {
        if (stopConfirmation is { } pending && !TaskStopEligible(pending.Tab))
            pending.Cancellation.Cancel();
        Changed(nameof(CanStopTask));
        Changed(nameof(TaskStopStatus));
    }

    internal async Task RequestTaskStopAsync(Func<TaskStopTarget, CancellationToken, Task<bool>> confirm)
    {
        if (!CanStopTask || ActiveTask is not { } tab || selected is not { } parent ||
            taskRead is not { } feed || agent is not IOwnedTaskStop service) return;
        var key = (parent.Id, tab.Id, tab.Child);
        using var confirmation = CancellationTokenSource.CreateLinkedTokenSource(feed.Token);
        stopConfirmation = (tab, confirmation);
        var submitting = false;
        try
        {
            Changed(nameof(CanStopTask));
            if (confirmation.IsCancellationRequested ||
                !await confirm(new(parent.Id, tab.Id, tab.Child, tab.Number), confirmation.Token)) return;
            if (confirmation.IsCancellationRequested || !TaskStopEligible(tab) || selected?.Id != parent.Id ||
                !ReferenceEquals(agent, service) || taskRead != feed) return;

            // Consume the attempt before sending. Feed reconnects, tab switches, and
            // ambiguous failures must not allow a second submission for this identity.
            taskStopAttempts.Add(key, "Sending stop request…");
            submitting = true;
        }
        catch (OperationCanceledException) when (confirmation.IsCancellationRequested) { }
        finally
        {
            stopConfirmation = null;
            if (!submitting) RefreshTaskStop();
        }
        if (!submitting) return;

        try
        {
            var request = service.StopOwnedTaskAsync(new()
            {
                ParentId = parent.Id, TaskId = tab.Id, ChildId = tab.Child
            }, lifetime);
            RefreshTaskStop();
            var result = await request;
            taskStopAttempts[key] = result.Requested
                ? "Stop requested · see task status for outcome"
                : "Stop was not requested.";
        }
        catch (Exception ex) when (ex is RpcException or IOException or InvalidOperationException or OperationCanceledException)
        {
            taskStopAttempts[key] = "Stop request was not confirmed. Check task status.";
        }
        finally { RefreshTaskStop(); }
    }
}
