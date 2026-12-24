using Grpc.Core;
using Wire = global::Agent;

namespace Cercano.Desktop;

public interface ICloudModelCatalogSession
{
    Task<CloudModelCatalogResult> ModelsAsync(string profile, CancellationToken token);
}

public enum CloudModelCapability
{
    Unknown, Supported, Unsupported,
}

public sealed record CloudModelSummary(
    string Id,
    string DisplayName,
    long ContextLength,
    CloudModelCapability Chat,
    CloudModelCapability Tools,
    CloudModelCapability Vision,
    CloudModelCapability Reasoning,
    IReadOnlyList<string> Aliases,
    bool Deprecated,
    string RetirementAt,
    string ReplacedBy,
    long? PriceIn,
    long? PriceOut);

public sealed record CloudModelCatalogResult(IReadOnlyList<CloudModelSummary> Models, bool Failed)
{
    // Fixed failure. The response Error wording never travels with the result;
    // the interface renders its own status text.
    internal static CloudModelCatalogResult Unavailable { get; } = new([], true);
}

public sealed partial class AgentSession : ICloudModelCatalogSession
{
    public async Task<CloudModelCatalogResult> ModelsAsync(string profile, CancellationToken token)
    {
        if (viewer) throw new InvalidOperationException("Read-only viewer.");
        ArgumentException.ThrowIfNullOrWhiteSpace(profile);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var ct = request.Token;
        ct.ThrowIfCancellationRequested();
        try
        {
            // One call only, on the same 12-second budget the terminal uses for the
            // cloud catalog picker (source/clients/cli/internal/ui/cloud_catalog_picker.go:184).
            using var call = client.ListCloudProfileModelsAsync(
                new Wire.ListCloudProfileModelsRequest { ProfileName = profile },
                deadline: DateTime.UtcNow.AddSeconds(12), cancellationToken: ct);
            var response = await call.ResponseAsync.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            // The response Error field means the fetch failed. The desktop shows a
            // fixed failure status instead of the agent's wording.
            if (response.Error.Length != 0) return CloudModelCatalogResult.Unavailable;
            return new CloudModelCatalogResult(response.Models.Select(Map).ToArray(), false);
        }
        catch (RpcException)
        {
            ct.ThrowIfCancellationRequested();
            // Never retried, and the agent's error text is not shown to the user.
            return CloudModelCatalogResult.Unavailable;
        }
    }

    private static CloudModelSummary Map(Wire.CloudModelInfo model)
    {
        var metadata = model.Metadata;
        return new CloudModelSummary(model.Id, model.DisplayName,
            metadata?.ContextLength ?? 0,
            Cap(metadata?.Chat), Cap(metadata?.Tools), Cap(metadata?.Vision), Cap(metadata?.Reasoning),
            metadata is null ? [] : metadata.Aliases.ToArray(),
            metadata?.Deprecated == true,
            metadata?.RetirementAt ?? "", metadata?.ReplacedBy ?? "",
            metadata is null || !metadata.HasPriceIn ? null : metadata.PriceIn,
            metadata is null || !metadata.HasPriceOut ? null : metadata.PriceOut);
    }

    private static CloudModelCapability Cap(Wire.CatalogCapability? capability) => capability switch
    {
        Wire.CatalogCapability.Supported => CloudModelCapability.Supported,
        Wire.CatalogCapability.Unsupported => CloudModelCapability.Unsupported,
        _ => CloudModelCapability.Unknown,
    };
}
