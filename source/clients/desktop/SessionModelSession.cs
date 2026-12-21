using System.Text.Json;
using System.Text.Json.Serialization;
using Agent;

namespace Cercano.Desktop;

internal sealed record SessionModelRoute(
    [property: JsonPropertyName("profile")] string Profile,
    [property: JsonPropertyName("model")] string Model);

internal sealed record SessionModelTier(
    [property: JsonPropertyName("tier")] string Tier,
    [property: JsonPropertyName("model")] string Model);

internal sealed record SessionModelStatus(
    [property: JsonPropertyName("effective")] SessionModelRoute? Effective,
    [property: JsonPropertyName("override"), JsonRequired] SessionModelRoute? Override,
    [property: JsonPropertyName("tiers")] SessionModelTier?[]? Tiers)
{
    public string EffectiveLabel => Effective is { } route
        ? $"{route.Profile} / {route.Model}" : "No effective cloud profile reported";
}

internal sealed record SessionModelChoice(string? Tier, string Label)
{
    public override string ToString() => Label;
}

// A fresh status read binds the advertised choices and write capability to this picker.
internal sealed class SessionModelOffer(SessionModelStatus status, bool supportsOwnedChange,
    Func<SessionModelChoice, CancellationToken, Task<SessionModelStatus>> change)
{
    public SessionModelStatus Status { get; } = status;
    public bool SupportsOwnedChange { get; } = supportsOwnedChange;
    public IReadOnlyList<SessionModelChoice> Choices { get; } = Array.AsReadOnly(ChoicesFor(status).ToArray());
    private int submitted;

    private static IEnumerable<SessionModelChoice> ChoicesFor(SessionModelStatus status)
    {
        if (!string.IsNullOrWhiteSpace(status.Effective?.Profile))
            foreach (var tier in (status.Tiers ?? []).OfType<SessionModelTier>()
                .Where(t => !string.IsNullOrWhiteSpace(t.Tier) && !string.IsNullOrWhiteSpace(t.Model))
                .DistinctBy(t => t.Tier, StringComparer.Ordinal))
                yield return new(tier.Tier, $"{tier.Tier} — {tier.Model}");
        if (status.Override != null) yield return new(null, "Clear override — use normal routing");
    }

    public Task<SessionModelStatus> ApplyAsync(SessionModelChoice choice, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!SupportsOwnedChange || !Choices.Any(c => ReferenceEquals(c, choice)) ||
            Interlocked.Exchange(ref submitted, 1) != 0)
            throw new InvalidOperationException("Chat model change is not available.");
        return change(choice, token);
    }
}

internal interface ISessionModelSession
{
    Task<SessionModelOffer> ReadSessionModelAsync(string id, string workDir, CancellationToken token);
}

public sealed partial class AgentSession : ISessionModelSession
{
    async Task<SessionModelOffer> ISessionModelSession.ReadSessionModelAsync(string id, string workDir, CancellationToken token)
    {
        if (viewer || pin == null || pin.Conversation != id)
            throw new InvalidOperationException("Chat model controls require the pinned owner terminal.");
        using var read = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        read.Token.ThrowIfCancellationRequested();
        var current = CurrentTransport;
        using var call = current.Client.SessionModelAsync(new()
        {
            ConversationId = id, WorkDir = workDir, Action = "status"
        }, deadline: DateTime.UtcNow.AddSeconds(10), cancellationToken: read.Token);
        var reply = await call.ResponseAsync.ConfigureAwait(false);
        read.Token.ThrowIfCancellationRequested();
        var status = DecodeSessionModel(reply);
        return new(status, reply.SupportsOwnedChange, ChangeAsync);

        async Task<SessionModelStatus> ChangeAsync(SessionModelChoice choice, CancellationToken changeToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, changeToken, closingToken);
            linked.Token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(current, CurrentTransport))
                throw new InvalidOperationException("The pinned terminal transport changed.");
            var request = new SessionModelRequest { ConversationId = id, WorkDir = workDir, Action = "clear" };
            if (choice.Tier is { } tier)
            {
                request.Action = "tier";
                request.Profile = status.Effective!.Profile;
                request.Model = tier;
            }
            // A lost reply does not prove the change failed. Never resend or use the legacy RPC.
            using var write = current.Client.ChangeOwnedSessionModelAsync(request,
                deadline: DateTime.UtcNow.AddSeconds(10), cancellationToken: linked.Token);
            var result = DecodeSessionModel(await write.ResponseAsync.ConfigureAwait(false));
            linked.Token.ThrowIfCancellationRequested();
            if ((result.Override == null) != (choice.Tier == null))
                throw new InvalidDataException("Chat model change was not confirmed.");
            return result;
        }
    }

    private static SessionModelStatus DecodeSessionModel(SessionModelResponse reply)
    {
        if (reply.Error.Length != 0) throw new InvalidDataException("Agent did not return chat model status.");
        return JsonSerializer.Deserialize<SessionModelStatus>(reply.ResultJson.Span)
            ?? throw new InvalidDataException("Agent did not return chat model status.");
    }
}
