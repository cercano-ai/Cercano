using Grpc.Core;
using Grpc.Core.Interceptors;

namespace Cercano.Desktop;

public sealed record RecoveryWarning(string Conversation, string Source, string Epoch, string Operation, string Destination);

public sealed partial class AgentSession
{
    private static readonly TimeSpan ClosingOwnerWait = TimeSpan.FromSeconds(5);
    private int reopening;
    // The owner already existed, so a new message could supersede work it is running.
    internal bool ReconnectedToLiveOwner => pin?.LiveOwner == true;

    public async Task<AgentSession> ReopenAsync(string conversation, Func<RecoveryWarning, Task<bool>> confirm,
        CancellationToken token, Func<string, Task<bool>>? takeover = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversation);
        ArgumentNullException.ThrowIfNull(confirm);
        if (viewer || pin == null) throw new InvalidOperationException("Reopen requires a pinned owner session.");
        if (Interlocked.Exchange(ref reopening, 1) != 0) throw new InvalidOperationException("Reopen already in progress.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        Transport? origin = null;
        Agent.LifecycleRecoverySelection? destination = null;
        try
        {
            using var initial = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            initial.CancelAfter(TimeSpan.FromSeconds(15));
            Agent.LifecycleOriginalRecovery offer;
            RecoveryWarning warning;
            await transportGate.WaitAsync(initial.Token).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            try
            {
                if (releaseStarted) throw new InvalidOperationException("Session release has already started.");
                origin = CurrentTransport;
                destination = pin.LatestDestination();
                var closingSince = System.Diagnostics.Stopwatch.StartNew();
                while (true)
                {
                    // Ask who has the chat before asking to resume it. This works even where
                    // the coordinator cannot inspect or stop hosts. Null: older coordinator.
                    var found = await LookupOwnerAsync(destination, conversation, initial.Token).ConfigureAwait(false);
                    Agent.LifecycleOwner? tried = null;
                    var triedUnreachable = false;
                    if (found?.State == Agent.ConversationOwnerState.Owned && found.Owner.Host != destination.Identity.Host &&
                        (found.Owner.Host == pin.Requester.Host ? pin.OwnLiveOwner(found.OwnerIdentity, found.Owner)
                            : pin.FindLiveOwner(found.OwnerIdentity, found.Owner)) is { } known)
                    {
                        var (session, closing, unreachable) = await TryReconnectAsync(known, takeover != null, initial.Token).ConfigureAwait(false);
                        if (session != null) return session;
                        if (closing && closingSince.Elapsed < ClosingOwnerWait)
                        {
                            await Task.Delay(250, initial.Token).ConfigureAwait(false);
                            continue;
                        }
                        tried = found.Owner;
                        triedUnreachable = unreachable;
                    }

                    Agent.LifecycleControlResponse reply;
                    try { reply = await ResumeAsync(destination, conversation, null, initial.Token).ConfigureAwait(false); }
                    catch (RpcException refusal) when (refusal.StatusCode == StatusCode.FailedPrecondition &&
                        destination.Identity.Host != pin.Requester.Host)
                    {
                        // The coordinator makes no offer when this session's own host has the chat.
                        return await ReconnectOwnHostAsync(conversation, refusal, initial.Token, takeover != null).ConfigureAwait(false);
                    }
                    if (reply.OriginalRecovery == null)
                        return await BindReopenedAsync(destination, conversation, reply, null, initial.Token, takeover != null,
                            existing: found?.Owner).ConfigureAwait(false);
                    offer = reply.OriginalRecovery;
                    if (!reply.ConfirmationRequired) throw new InvalidOperationException("Recovery requires fresh confirmation.");
                    warning = ValidateOffer(destination, conversation, offer);

                    // The offer names the exact live owner. Reconnect there before
                    // offering to stop it; only a missing, unreachable or no longer
                    // retained owner reaches the warning. Failed verification does not.
                    // A verified owner that is unreachable may just be exiting on restart: the
                    // coordinator then resumes the chat by itself. Recheck with a fresh lookup
                    // and an ordinary (challenge-free) resume within the same bounded wait before
                    // warning. Retired, stale, unverified or missing owners warn at once.
                    bool waitable;
                    if (offer.Operation.Owner.Equals(tried)) waitable = triedUnreachable;
                    else if (pin.FindLiveOwner(offer.Operation.Source, offer.Operation.Owner) is not { } live) break;
                    else
                    {
                        var (reconnected, stillClosing, unreachable) =
                            await TryReconnectAsync(live, takeover != null, initial.Token).ConfigureAwait(false);
                        if (reconnected != null) return reconnected;
                        waitable = stillClosing || unreachable;
                    }
                    if (!waitable || closingSince.Elapsed >= ClosingOwnerWait) break;
                    await Task.Delay(250, initial.Token).ConfigureAwait(false);
                }
            }
            finally { transportGate.Release(); }

            // Never hold the transport gate across user input (including window close).
            lifetime.Token.ThrowIfCancellationRequested();
            if (!await confirm(warning).WaitAsync(lifetime.Token).ConfigureAwait(false))
                throw new OperationCanceledException("Recovery declined.", lifetime.Token);

            using var recovery = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            recovery.CancelAfter(TimeSpan.FromSeconds(30));
            await transportGate.WaitAsync(recovery.Token).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            try
            {
                if (releaseStarted || !ReferenceEquals(origin, transport) || !destination.Equals(pin.LatestDestination()))
                    throw new InvalidOperationException("Session or destination changed; request a fresh recovery offer.");
                var reply = await ResumeAsync(destination, conversation, offer.Challenge, recovery.Token).ConfigureAwait(false);
                return await BindReopenedAsync(destination, conversation, reply, offer, recovery.Token, takeover != null).ConfigureAwait(false);
            }
            finally { transportGate.Release(); }
        }
        catch (AttachmentConflict conflict) when (takeover != null)
        {
            await conflict.ConfirmAsync(takeover, lifetime.Token).ConfigureAwait(false);
            await transportGate.WaitAsync(lifetime.Token).ConfigureAwait(false);
            try
            {
                if (releaseStarted || transport != origin || !pin.LatestDestination().Equals(destination))
                    throw new InvalidOperationException("Session changed; reopen the conversation again.");
                return await conflict.AttachAsync(lifetime.Token).ConfigureAwait(false);
            }
            finally { transportGate.Release(); }
        }
        finally { Volatile.Write(ref reopening, 0); }
    }

    // No session means the owner is unreachable or no longer has the chat. Closing
    // means it should release the chat by itself. Unreachable means it may be exiting
    // (restart) or gone; only a bounded wait tells them apart. Any other failure propagates.
    private async Task<(AgentSession? Session, bool Closing, bool Unreachable)> TryReconnectAsync(PinnedHost live,
        bool offerTakeover, CancellationToken token)
    {
        try
        {
            return (await ConnectAsync(live.Address, live, token, requireIsolation: isolated,
                offerTakeover: offerTakeover).ConfigureAwait(false), false, false);
        }
        catch (InvalidOperationException refused) when (refused.Data["RetainedState"] is Agent.RetainedSessionState)
        {
            return (null, refused.Data["RetainedState"] is Agent.RetainedSessionState.Closed or Agent.RetainedSessionState.Released,
                false);
        }
        catch (RpcException error) when (error.StatusCode is StatusCode.Unavailable or StatusCode.DeadlineExceeded)
        {
            token.ThrowIfCancellationRequested();
            return (null, false, true);
        }
    }

    // Read-only. Only a coordinator without this method returns null; a refusal or an
    // inconsistent answer is an error, never permission to continue to recovery.
    private async Task<Agent.LookupConversationOwnerResponse?> LookupOwnerAsync(Agent.LifecycleRecoverySelection destination,
        string conversation, CancellationToken token)
    {
        bool requireIsolation = IsolationRequested() || isolated;
        using var control = CreateTransport(PinnedHost.LoopbackAddress(destination.Endpoint),
            PinnedHost.ControlAuthentication(destination), requireIsolation);
        await CheckCredentialIsolationAsync(control, requireIsolation, token).ConfigureAwait(false);
        Agent.LookupConversationOwnerResponse reply;
        try
        {
            using var call = control.Client.LookupConversationOwnerAsync(new()
                { Target = destination.Identity, ConversationId = conversation }, cancellationToken: token);
            reply = await call.ResponseAsync.ConfigureAwait(false);
        }
        catch (RpcException old) when (old.StatusCode == StatusCode.Unimplemented) { return null; }
        var named = reply.Owner is { Host.Length: > 0, Epoch.Length: > 0 } owner && owner.Conversation == conversation;
        var valid = destination.Identity.Equals(reply.Identity) && reply.State switch
        {
            Agent.ConversationOwnerState.Unowned => reply.Owner == null && reply.OwnerIdentity == null,
            Agent.ConversationOwnerState.Reserved => named && reply.OwnerIdentity == null,
            Agent.ConversationOwnerState.Owned => named && reply.OwnerIdentity?.Host == reply.Owner!.Host &&
                (reply.Owner.Host != destination.Identity.Host || destination.Identity.Equals(reply.OwnerIdentity)),
            _ => false
        };
        return valid ? reply : throw new InvalidOperationException("Owner lookup returned an inconsistent identity.");
    }

    // Ordinary acquisition returns existing ownership on this host, or refuses if
    // another host has the chat. It never transfers or stops anything.
    private async Task<AgentSession> ReconnectOwnHostAsync(string conversation, RpcException refusal,
        CancellationToken token, bool offerTakeover)
    {
        PinnedHost own;
        try
        {
            var control = new Agent.Agent.AgentClient(CurrentTransport.Channel.Intercept(_ => pin!.Authentication));
            own = await pin!.AcquireConversationAsync(control, conversation, token).ConfigureAwait(false);
        }
        catch (RpcException)
        {
            token.ThrowIfCancellationRequested();
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(refusal);
            throw;
        }
        // Same host: only a takeover (another attached client) marks this live.
        return await ConnectAsync(own.Address, own, token, requireIsolation: isolated, offerTakeover: offerTakeover).ConfigureAwait(false);
    }

    // Never send a destination endpoint. It authorizes the coordinator to transfer
    // a live chat, which revokes its terminal and cancels its work without asking.
    private async Task<Agent.LifecycleControlResponse> ResumeAsync(Agent.LifecycleRecoverySelection destination,
        string conversation, string? challenge, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool requireIsolation = IsolationRequested() || isolated;
        using var control = CreateTransport(PinnedHost.LoopbackAddress(destination.Endpoint),
            PinnedHost.ControlAuthentication(destination), requireIsolation);
        await CheckCredentialIsolationAsync(control, requireIsolation, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        using var call = control.Client.LifecycleResumeAsync(new()
        {
            Target = destination.Identity, Requester = pin!.Requester, Owner = new() { Conversation = conversation },
            RecoveryChallenge = challenge ?? "", ConfirmOriginalRecovery = challenge != null
        }, cancellationToken: token);
        var reply = await call.ResponseAsync.ConfigureAwait(false);
        if (!destination.Identity.Equals(reply.Identity)) throw new InvalidOperationException("Resume returned different destination.");
        return reply;
    }

    private static RecoveryWarning ValidateOffer(Agent.LifecycleRecoverySelection destination, string conversation,
        Agent.LifecycleOriginalRecovery offer)
    {
        var op = offer.Operation;
        var id = destination.Identity;
        // Exact equality also binds the offer to the validated loopback endpoint and token path.
        if (offer.Legacy || offer.Takeover || offer.Challenge.Length == 0 || !destination.Equals(offer.Selection) ||
            op?.Source is not { Host.Length: > 0 } source || source.Store != id.Store || source.Host == id.Host ||
            !source.Equals(op.Target) || !id.Equals(op.Destination) || op.LegacyProcessIdentity.Length == 0 ||
            op.HandoverId.Length == 0 || op.Owner is not { Epoch.Length: > 0 } owner ||
            owner.Conversation != conversation || owner.Host != source.Host)
            throw new InvalidOperationException("Invalid contained-source recovery offer.");
        return new(conversation, source.Host, owner.Epoch, op.HandoverId, id.Host);
    }

    private Task<AgentSession> BindReopenedAsync(Agent.LifecycleRecoverySelection destination, string conversation,
        Agent.LifecycleControlResponse reply, Agent.LifecycleOriginalRecovery? offer, CancellationToken token, bool offerTakeover,
        Agent.LifecycleOwner? existing = null)
    {
        var owner = reply.Owner;
        if (reply.ConfirmationRequired || !reply.Ready || reply.Pending || owner is not { Epoch.Length: > 0 } ||
            owner.Conversation != conversation || owner.Host != destination.Identity.Host)
            throw new InvalidOperationException("Reopen returned no validated ownership.");
        if (offer != null && (!reply.CurrentOwner || owner.Epoch == offer.Operation.Owner.Epoch ||
            reply.OperationId != offer.Operation.HandoverId || !offer.Operation.Equals(reply.OriginalRecovery?.Operation) ||
            !offer.Selection.Equals(reply.OriginalRecovery?.Selection)))
            throw new InvalidOperationException("Recovery returned unvalidated current ownership.");
        var reopened = pin!.Destination(destination, owner);
        // Another host already had it, perhaps with work running. This client's own
        // host is live only after a takeover, which marks it in TerminalTakeover.
        reopened.LiveOwner = owner.Equals(existing) && owner.Host != pin.Requester.Host;
        return ConnectAsync(reopened.Address, reopened, token, requireIsolation: isolated, offerTakeover: offerTakeover);
    }
}
