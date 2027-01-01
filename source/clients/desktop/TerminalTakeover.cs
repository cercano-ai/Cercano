using Grpc.Core;
using Google.Protobuf;

namespace Cercano.Desktop;

public sealed partial class AgentSession
{
    private static string? TakeoverTarget(RpcException error)
    {
        if (error.StatusCode != StatusCode.AlreadyExists) return null;
        var details = error.Trailers.Where(t => t.Key == "grpc-status-details-bin").ToArray();
        if (details.Length != 1) return null;
        try
        {
            var status = Google.Rpc.Status.Parser.ParseFrom(details[0].ValueBytes);
            if (status.Code != (int)StatusCode.AlreadyExists) return null;
            string? target = null;
            foreach (var detail in status.Details)
            {
                if (!detail.TryUnpack<Google.Rpc.ErrorInfo>(out var info) || info.Reason != "CONVERSATION_CLIENT_ATTACHED") continue;
                if (target != null || !info.Metadata.TryGetValue("terminal", out target) ||
                    string.IsNullOrEmpty(target) || target.Any(c => c < '!' || c > '~')) return null;
            }
            return target;
        }
        catch (InvalidProtocolBufferException) { return null; }
    }

    // Keep the original pin, not a selection path. Do not repeat LifecycleResume or
    // let the startup deadline expire while the user reads the warning.
    private sealed class AttachmentConflict(PinnedHost host, bool isolated, string target) : Exception
    {
        public async Task ConfirmAsync(Func<string, Task<bool>> confirm, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!await confirm(host.Conversation).WaitAsync(token).ConfigureAwait(false))
                throw new OperationCanceledException("Takeover declined.", token);
        }

        public async Task<AgentSession> AttachAsync(CancellationToken token)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            host.LiveOwner = true; // another terminal was attached, so work may be running
            return await ConnectAsync(host.Address, host, deadline.Token, requireIsolation: isolated,
                expectedTerminal: target).ConfigureAwait(false);
        }
    }
}

public sealed partial class AgentSession
{
    private readonly TaskCompletionSource revoked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task ControlLost => revoked.Task;
    internal CancellationToken Closing => closingToken;

    private async Task MonitorAttachmentAsync(Transport source)
    {
        // The initiator receives its own output separately. Consume the standing
        // attachment without duplicating replay or exposing its prompts as actions,
        // except for input requests: ask_user questions only travel here, so fold
        // their snapshot/open/close frames into the session's live state.
        try
        {
            var reader = source.Attachment!.ResponseStream;
            while (await reader.MoveNext(closingToken).ConfigureAwait(false))
            {
                if (reader.Current.PayloadCase == Agent.StreamProcessResponse.PayloadOneofCase.InputRequests)
                    ObserveInputRequests(source, reader.Current.InputRequests);
            }
        }
        catch (RpcException error) when (error.StatusCode == StatusCode.PermissionDenied)
        {
            if (transport == source && !closingToken.IsCancellationRequested) revoked.TrySetResult();
        }
        catch (Exception error) when (error is RpcException or OperationCanceledException or IOException or ObjectDisposedException)
        {
            // A transport interruption alone does not establish revocation.
        }
        finally { EndInputQuestions(source); }
    }
}

public sealed partial class WorkspaceViewModel
{
    private bool LostControl => agent is AgentSession { ControlLost.IsCompletedSuccessfully: true };

    private async Task WatchControlAsync(IAgentSession? owner = null)
    {
        if ((owner ?? agent) is not AgentSession { IsPinned: true } session) return;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime, session.Closing);
        try { await session.ControlLost.WaitAsync(stop.Token); }
        catch (OperationCanceledException)
        {
            if (lifetime.IsCancellationRequested) return;
            ForgetUnownedChildDetails(); // the session closed
            if (session.PinnedConversation is { } closed) ForgetPrivateSummary(closed);
            return;
        }
        ForgetUnownedChildDetails();
        if (!lifetime.IsCancellationRequested && session.PinnedConversation is { } lost) ForgetPrivateSummary(lost);
        if (stop.IsCancellationRequested || session.PinnedConversation is not { } id ||
            (agent != session && retained.GetValueOrDefault(id) != session)) return;
        prompts.Remove(id);
        ClearAuth(id);
        ApplyInputQuestions(id, [], false);
        // A revoked background owner can no longer be selected as an owned chat.
        // Keep the foreground connection available for the existing recovery UI.
        if (ForgetRetainedOwner(session)) session.Dispose();
        RefreshInputAttention();
        Changed(nameof(Status));
        UpdateActions();
    }
}
