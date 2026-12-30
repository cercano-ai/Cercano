using System.Runtime.CompilerServices;
using Grpc.Core;
using Wire = global::Agent;

[assembly: InternalsVisibleTo("Cercano.Desktop.WindowTests")]

namespace Cercano.Desktop;

internal interface ILocalEmbeddingModelsSession
{
    Task<Wire.ListModelsResponse> ListEmbeddingCandidatesAsync(CancellationToken token);
}

public sealed partial class AgentSession : ILocalEmbeddingModelsSession
{
    async Task<Wire.ListModelsResponse> ILocalEmbeddingModelsSession.ListEmbeddingCandidatesAsync(CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        request.Token.ThrowIfCancellationRequested();
        using var call = client.ListModelsAsync(new(), deadline: DateTime.UtcNow.AddSeconds(3), cancellationToken: request.Token);
        return await call.ResponseAsync.ConfigureAwait(false);
    }
}

internal sealed class LocalModelTiers
{
    internal sealed record Slot(string Tier, string Label);
    internal sealed record Candidate(string Value, string Id, string Runtime, bool EngineListed = false);
    internal enum Outcome { Stale, Refused, Unverified, Saved, ClearAccepted }
    internal sealed record Result(Outcome Outcome, LocalModelTiers? Readback = null);

    internal static IReadOnlyList<Slot> Slots { get; } = Array.AsReadOnly<Slot>([
        new("most_capable", "Most capable"), new("everyday", "Everyday"),
        new("fast_light", "Fast light"), new("fast_light_text", "Fast light text"),
        new("vision", "Vision"), new("embedding", "Embedding")]);

    private readonly Dictionary<string, string> effective = new(StringComparer.Ordinal);
    private readonly IReadOnlyList<Candidate> downloaded;
    private readonly IReadOnlyList<Candidate> embedding;
    internal string Runtime { get; }
    internal bool Editable { get; private init; }

    private LocalModelTiers(Wire.GetConfigResponse config, string runtime, IReadOnlyList<Candidate> downloaded,
        IReadOnlyList<Candidate> embedding)
    {
        Runtime = runtime;
        this.downloaded = downloaded;
        this.embedding = embedding;
        foreach (var slot in Slots)
        {
            config.ModelTiers.TryGetValue(Key(slot), out var value);
            effective[slot.Tier] = slot.Tier == "embedding" && string.IsNullOrEmpty(value) ? config.EmbeddingModel : value ?? "";
        }
    }

    internal string Key(Slot slot) => $"{Runtime}.{slot.Tier}";
    internal string Effective(Slot slot) => effective[slot.Tier];
    internal IReadOnlyList<Candidate> Candidates(Slot slot) => slot.Tier == "embedding" ? embedding : downloaded;

    internal static bool IsReadError(Exception error) =>
        error is RpcException or IOException or OperationCanceledException or InvalidOperationException;

    private static string? ActiveRuntime(Wire.GetConfigResponse config)
    {
        if (RuntimeConfig.Names.Contains(config.OpenRuntime)) return config.OpenRuntime;
        // Match the CLI default, but don't accept an empty reply as a usable read-back.
        return config.OpenRuntime == "" && (config.Port != "" || config.EmbeddingModel != "" ||
            Slots.Any(slot => config.ModelTiers.ContainsKey($"llama_server.{slot.Tier}"))) ? "llama_server" : null;
    }

    private static bool CanEdit(Wire.GetConfigResponse response, IGeneralConfigSession session) =>
        ConfigAccess.Read(response, session.IsPinned).Allows("model_tier_key", "model_tier_value");

    private static IEnumerable<Candidate> Downloaded(Wire.ListRuntimeModelsResponse? inventory) =>
        inventory?.Models.Where(m => m.Acquisition is "" or "download" &&
                m.DownloadState.Equals("downloaded", StringComparison.OrdinalIgnoreCase))
            .Select(m => new Candidate(m.DisplayName == "" ? m.Id : m.DisplayName, m.Id, m.Runtime))
            .Where(m => Usable(m.Value)) ?? [];

    private static bool Usable(string value) => !string.IsNullOrWhiteSpace(value) && value != "-";

    private static async Task<Candidate[]> EngineListedAsync(ILocalModelsSession inventory, string runtime, CancellationToken token)
    {
        if (inventory is not ILocalEmbeddingModelsSession session) return [];
        try
        {
            var response = await session.ListEmbeddingCandidatesAsync(token).WaitAsync(token);
            return response.Models.Where(m => Usable(m.Name)).Select(m => new Candidate(m.Name, "", runtime, true)).ToArray();
        }
        catch (Exception error) when (!token.IsCancellationRequested && IsReadError(error))
        {
            return []; // Like the CLI, the embedding picker still offers downloaded inventory models.
        }
    }

    internal static async Task<LocalModelTiers?> ReadAsync(IGeneralConfigSession config, ILocalModelsSession inventory,
        Wire.ListRuntimeModelsResponse? models, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var response = await config.ReadGeneralConfigAsync(token).WaitAsync(token);
        if (ActiveRuntime(response) is not { } runtime) return null;
        var downloaded = Downloaded(models).ToArray();
        var listed = await EngineListedAsync(inventory, runtime, token);
        return new(response, runtime, downloaded.Distinct().ToArray(),
            listed.Concat(downloaded).Distinct().ToArray()) { Editable = CanEdit(response, config) };
    }

    // Snapshot validation is best-effort: UpdateConfig has no conditional-write or revision field.
    // Recheck the candidate first, then read the active runtime and effective slot just before writing.
    internal async Task<Result> ApplyAsync(IGeneralConfigSession config, ILocalModelsSession inventory,
        Slot slot, Candidate? candidate, Func<bool> current, CancellationToken token)
    {
        bool CanWrite() => !token.IsCancellationRequested && current();
        if (!CanWrite() || !Slots.Contains(slot) || candidate != null && !Candidates(slot).Contains(candidate))
            return new(Outcome.Stale);

        if (candidate != null)
        {
            var fresh = candidate.EngineListed ? await EngineListedAsync(inventory, Runtime, token) :
                Downloaded(await inventory.ListRuntimeModelsAsync(token).WaitAsync(token)).ToArray();
            if (!CanWrite() || !fresh.Contains(candidate)) return new(Outcome.Stale);
        }
        var before = await config.ReadGeneralConfigAsync(token).WaitAsync(token);
        if (!CanWrite() || ActiveRuntime(before) != Runtime ||
            new LocalModelTiers(before, Runtime, downloaded, embedding).Effective(slot) != Effective(slot))
            return new(Outcome.Stale);

        if (!CanEdit(before, config)) return new(Outcome.Refused);

        var patch = new Wire.UpdateConfigRequest { ModelTierKey = Key(slot), ModelTierValue = candidate?.Value ?? "-" };
        var reply = await config.UpdateGeneralConfigAsync(patch, token).WaitAsync(token);
        if (!current() || token.IsCancellationRequested) return new(Outcome.Unverified);
        if (!reply.Success) return new(Outcome.Refused);
        var after = await config.ReadGeneralConfigAsync(token).WaitAsync(token);
        if (!current() || token.IsCancellationRequested || ActiveRuntime(after) != Runtime) return new(Outcome.Unverified);
        var readback = new LocalModelTiers(after, Runtime, downloaded, embedding) { Editable = CanEdit(after, config) };
        // The read-side map exposes effective values (including defaults), not override presence.
        return new(candidate == null ? Outcome.ClearAccepted :
            readback.Effective(slot) == candidate.Value ? Outcome.Saved : Outcome.Unverified, readback);
    }
}
