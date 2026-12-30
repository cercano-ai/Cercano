using System.Text.Json;
using System.Text.Json.Serialization;
using Agent;

namespace Cercano.Desktop;

internal sealed record SessionModelRoute(
    [property: JsonPropertyName("profile")] string Profile,
    [property: JsonPropertyName("model")] string Model,
    // Set when the chat follows this tier's settings. Profile and Model are then what it
    // resolves to now, or empty when the settings no longer define it.
    [property: JsonPropertyName("tier")] string? Tier = null);

// What the agent's settings select, ignoring any choice made for the chat.
internal sealed record SessionModelDefault(
    [property: JsonPropertyName("tier")] string? Tier,
    [property: JsonPropertyName("profile")] string Profile,
    [property: JsonPropertyName("provider")] string Provider,
    [property: JsonPropertyName("model")] string Model);

internal sealed record SessionModelAccount(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("provider")] string? Provider,
    [property: JsonPropertyName("provider_label")] string? Label)
{
    // The name the user gave the account, if any. Name stays the route key.
    [JsonPropertyName("display_name")] public string? DisplayName { get; init; }
}

internal sealed record SessionModelTier(
    [property: JsonPropertyName("tier")] string Tier,
    [property: JsonPropertyName("model")] string Model);

internal sealed record SessionModelStatus(
    [property: JsonPropertyName("effective")] SessionModelRoute? Effective,
    [property: JsonPropertyName("override"), JsonRequired] SessionModelRoute? Override,
    [property: JsonPropertyName("tiers")] SessionModelTier?[]? Tiers)
{
    [JsonPropertyName("default")] public SessionModelDefault? Default { get; init; }
    // Null from an older agent, which saves a tier as the exact model it has now.
    [JsonPropertyName("configured_tiers")] public SessionModelDefault[]? ConfiguredTiers { get; init; }
    [JsonPropertyName("profiles")] public SessionModelAccount[]? Accounts { get; init; }

    /// The provider name, with the account name when two accounts share a provider.
    public string AccountLabel(string profile)
    {
        var accounts = Accounts ?? [];
        if (accounts.FirstOrDefault(a => a.Name == profile) is not { } account)
            return Default is { } route && route.Profile == profile ? route.Provider : profile;
        if (!string.IsNullOrWhiteSpace(account.DisplayName)) return account.DisplayName;
        var label = Label(account);
        return accounts.Count(a => Label(a) == label) > 1 ? $"{label} ({profile})" : label;
    }

    public string AccountName(string profile) =>
        Accounts?.FirstOrDefault(a => a.Name == profile)?.DisplayName is { Length: > 0 } name ? name : profile;

    private static string Label(SessionModelAccount account) =>
        !string.IsNullOrWhiteSpace(account.Label) ? account.Label :
        !string.IsNullOrWhiteSpace(account.Provider) ? account.Provider : account.Name;

    public string EffectiveLabel => Effective is { } route
        ? $"{AccountName(route.Profile)} / {route.Model}" : "No effective cloud profile reported";
}

// A tier, an exact pinned model, or neither: return to normal routing.
internal sealed record SessionModelChoice(string? Tier, string Label, SessionModelRoute? Pin = null)
{
    public override string ToString() => Label;
}

// A fresh status read binds the advertised choices and write capability to this picker.
internal sealed class SessionModelOffer(SessionModelStatus status, bool supportsOwnedChange,
    Func<SessionModelChoice, CancellationToken, Task<SessionModelStatus>> change,
    Func<string, CancellationToken, Task<CloudModelCatalogResult>>? models = null)
{
    public SessionModelStatus Status { get; } = status;
    public bool SupportsOwnedChange { get; } = supportsOwnedChange;
    public IReadOnlyList<SessionModelChoice> Choices { get; } = Array.AsReadOnly(ChoicesFor(status).ToArray());
    private int submitted;

    private static IEnumerable<SessionModelChoice> ChoicesFor(SessionModelStatus status)
    {
        if (status.ConfiguredTiers is { } configured)
        {
            foreach (var tier in configured)
                yield return new(tier.Tier, $"{tier.Tier} — {status.AccountLabel(tier.Profile)} / {tier.Model}");
        }
        else if (!string.IsNullOrWhiteSpace(status.Effective?.Profile))
            foreach (var tier in (status.Tiers ?? []).OfType<SessionModelTier>()
                .Where(t => !string.IsNullOrWhiteSpace(t.Tier) && !string.IsNullOrWhiteSpace(t.Model))
                .DistinctBy(t => t.Tier, StringComparer.Ordinal))
                yield return new(tier.Tier, $"{tier.Tier} — {tier.Model}");
        if (status.Override != null) yield return new(null, "Clear override — use normal routing");
    }

    /// The models one configured account reports now.
    public Task<CloudModelCatalogResult> ModelsAsync(string account, CancellationToken token) =>
        models?.Invoke(account, token) ?? Task.FromResult(CloudModelCatalogResult.Unavailable);

    public static SessionModelChoice Pin(string account, string model) => new(null, $"{account} / {model}", new(account, model));

    private bool Offers(SessionModelChoice choice) => choice.Pin is { } pin
        ? !string.IsNullOrWhiteSpace(pin.Model) && Status.Accounts?.Any(a => a.Name == pin.Profile) == true
        : Choices.Any(c => ReferenceEquals(c, choice));

    public Task<SessionModelStatus> ApplyAsync(SessionModelChoice choice, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!SupportsOwnedChange || !Offers(choice) ||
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
        return new(status, reply.SupportsOwnedChange, ChangeAsync, ModelsAsync);

        async Task<SessionModelStatus> ChangeAsync(SessionModelChoice choice, CancellationToken changeToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, changeToken, closingToken);
            linked.Token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(current, CurrentTransport))
                throw new InvalidOperationException("The pinned terminal transport changed.");
            var request = new SessionModelRequest { ConversationId = id, WorkDir = workDir, Action = "clear" };
            var follows = choice.Tier != null && status.ConfiguredTiers != null;
            if (choice.Pin is { } pinned)
                (request.Action, request.Profile, request.Model) = ("set", pinned.Profile, pinned.Model);
            else if (follows)
                (request.Action, request.Model) = ("follow", choice.Tier!);
            else if (choice.Tier is { } tier)
                (request.Action, request.Profile, request.Model) = ("tier", status.Effective!.Profile, tier);
            // A lost reply does not prove the change failed. Never resend or use the legacy RPC.
            using var write = current.Client.ChangeOwnedSessionModelAsync(request,
                deadline: DateTime.UtcNow.AddSeconds(10), cancellationToken: linked.Token);
            var result = DecodeSessionModel(await write.ResponseAsync.ConfigureAwait(false));
            linked.Token.ThrowIfCancellationRequested();
            var confirmed = choice.Pin != null ? result.Override == choice.Pin
                : follows ? result.Override?.Tier == choice.Tier
                : (result.Override == null) == (choice.Tier == null);
            if (!confirmed)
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
