namespace Cercano.Desktop;

public sealed record RecoveryWarning(string Conversation, string Source, string Epoch, string Operation, string Destination);

public sealed partial class AgentSession
{
    private int reopening;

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
                var reply = await ResumeAsync(destination, conversation, null, initial.Token).ConfigureAwait(false);
                if (reply.OriginalRecovery == null)
                    return await BindReopenedAsync(destination, conversation, reply, null, initial.Token, takeover != null).ConfigureAwait(false);
                offer = reply.OriginalRecovery;
                if (!reply.ConfirmationRequired) throw new InvalidOperationException("Recovery requires fresh confirmation.");
                warning = ValidateOffer(destination, conversation, offer);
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
            DestinationEndpoint = challenge == null ? destination.Endpoint : "",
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
        Agent.LifecycleControlResponse reply, Agent.LifecycleOriginalRecovery? offer, CancellationToken token, bool offerTakeover)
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
        return ConnectAsync(reopened.Address, reopened, token, requireIsolation: isolated, offerTakeover: offerTakeover);
    }
}
