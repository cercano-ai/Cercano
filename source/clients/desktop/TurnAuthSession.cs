using System.Runtime.CompilerServices;
using Grpc.Core;
using Wire = global::Agent;

namespace Cercano.Desktop;

public interface ITurnAuthSession : ICloudLoginSession
{
    IAsyncEnumerable<LoginStep> ReauthenticateAsync(Wire.AuthenticationRequired challenge, CancellationToken token);
    Task<bool> DecideAuthAsync(Wire.AuthenticationRequired challenge, string decision, CancellationToken token);
}

public sealed partial class AgentSession : ITurnAuthSession
{
    public async IAsyncEnumerable<LoginStep> ReauthenticateAsync(Wire.AuthenticationRequired challenge,
        [EnumeratorCancellation] CancellationToken token)
    {
        _ = GetTurnAuthScope(challenge);
        var profile = challenge.ProfileName;
        ArgumentException.ThrowIfNullOrWhiteSpace(profile);
        var claude = challenge.Provider switch
        {
            "anthropic" => true,
            "openai-responses" => false,
            _ => throw new InvalidOperationException("This provider does not support cloud sign-in.")
        };
        // A fresh, bounded correlation ID for each stream, including retries of the same gate.
        var attempt = Guid.NewGuid().ToString("N");
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var ct = request.Token;
        ct.ThrowIfCancellationRequested();

        // Never fall back to onboarding: it can change profile settings.
        var steps = ReadLoginStepsAsync(
            () => client.ReauthenticateCloud(new Wire.CloudReauthenticationRequest { ProfileName = profile, AttemptId = attempt },
                cancellationToken: ct),
            e =>
            {
                if (e.ProfileName != profile || e.AttemptId != attempt)
                    throw new InvalidOperationException("Cloud sign-in response did not match the request.");
                return claude
                    ? new LoginStep(e.AuthorizeUrl, e.ManualAuthorizeUrl, "", e.LoginId, e.Done, e.Ok)
                    : new LoginStep(e.VerificationUrl, "", e.UserCode, "", e.Done, e.Ok);
            }, ct);
        await foreach (var step in steps.ConfigureAwait(false))
        {
            yield return step;
            if (step.Done) yield break;
        }
        throw LoginRpcFailure(ct);
    }

    public async Task<bool> DecideAuthAsync(Wire.AuthenticationRequired challenge, string decision, CancellationToken token)
    {
        var (chat, requestId) = GetTurnAuthScope(challenge);
        if (decision is not ("fallback" or "cancel"))
            throw new ArgumentException("Expected fallback or cancel.", nameof(decision));

        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var ct = request.Token;
        ct.ThrowIfCancellationRequested();
        try
        {
            using var call = client.ResolveAuthenticationAsync(new Wire.AuthenticationDecisionRequest
            {
                ConversationId = chat, RequestId = requestId, Decision = decision
            }, deadline: DateTime.UtcNow.AddSeconds(5), cancellationToken: ct);
            await call.ResponseAsync.ConfigureAwait(false);
            return true;
        }
        catch (RpcException)
        {
            ct.ThrowIfCancellationRequested();
            return false;
        }
    }

    private (string Chat, string RequestId) GetTurnAuthScope(Wire.AuthenticationRequired challenge)
    {
        EnsureCloudLoginAllowed();
        ArgumentNullException.ThrowIfNull(challenge);
        var chat = challenge.ConversationId;
        var requestId = challenge.RequestId;
        ArgumentException.ThrowIfNullOrWhiteSpace(chat);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        if (pin != null && pin.Conversation != chat)
            throw new InvalidOperationException("Wrong pinned conversation.");
        if (challenge.Resolved)
            throw new InvalidOperationException("The authentication request is already resolved.");
        return (chat, requestId);
    }
}
