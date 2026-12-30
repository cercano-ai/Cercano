using Grpc.Core;
using Wire = global::Agent;

namespace Cercano.Desktop;

/// <summary>One quality level: the saved choice (empty follows the recommendation) and that recommendation.</summary>
public sealed record QualityModel(string Selected, string Recommended);

public sealed record CloudQuality(QualityModel Premium, QualityModel Standard, QualityModel Light)
{
    internal static CloudQuality From(Wire.CloudProfileInfo profile)
    {
        QualityModel Read(string quality) => new(
            profile.ModelChoices?.TierOverrides.GetValueOrDefault(quality) ?? "",
            profile.RecommendedQualityModels.GetValueOrDefault(quality) ?? "");
        return new(Read("premium"), Read("standard"), Read("economy"));
    }

    internal bool SameChoices(CloudQuality other) => Premium.Selected == other.Premium.Selected &&
        Standard.Selected == other.Standard.Selected && Light.Selected == other.Light.Selected;
}

public enum CloudEditResult
{
    Saved, NotApplied, Changed, Rejected, Unsupported, Unconfirmed,
}

public interface ICloudAccountEdit
{
    /// <summary>Changes only the display name. An empty label restores the profile name.</summary>
    Task<CloudEditResult> RenameAccountAsync(string name, string label, CancellationToken token);
    Task<CloudEditResult> SaveQualityAsync(string name, CloudQuality expected, CloudQuality draft, CancellationToken token);
}

public sealed partial class AgentSession : ICloudAccountEdit
{
    public Task<CloudEditResult> RenameAccountAsync(string name, string label, CancellationToken token)
    {
        label = label.Trim();
        if (label == name) label = "";
        var before = "";
        return EditAccountAsync(name, current =>
            {
                before = current.ProfileLabel;
                return new() { Name = name, ProfileLabel = label };
            },
            // An older agent accepts the request but ignores the unknown field. A newer one may
            // normalize the label, so only an unchanged value means that it was ignored.
            saved => saved.ProfileLabel == label || saved.ProfileLabel != before
                ? CloudEditResult.Saved : CloudEditResult.Unsupported, token);
    }

    public Task<CloudEditResult> SaveQualityAsync(string name, CloudQuality expected, CloudQuality draft, CancellationToken token) =>
        EditAccountAsync(name, current =>
        {
            if (!CloudQuality.From(current).SameChoices(expected)) return null;
            // The agent replaces all choices, so keep the image model and any other saved entry.
            var choices = current.ModelChoices?.Clone() ?? new();
            foreach (var (quality, model) in new[] { ("premium", draft.Premium), ("standard", draft.Standard), ("economy", draft.Light) })
            {
                if (model.Selected.Length == 0) choices.TierOverrides.Remove(quality);
                else choices.TierOverrides[quality] = model.Selected;
            }
            return new() { Name = name, ModelChoices = choices };
        }, saved => CloudQuality.From(saved).SameChoices(draft) ? CloudEditResult.Saved : CloudEditResult.Changed, token);

    // Reads the account, sends one sparse update and reads it back. Omitted connection fields keep
    // their saved values on the agent. The update is never retried and agent error text is not shown.
    private async Task<CloudEditResult> EditAccountAsync(string name,
        Func<Wire.CloudProfileInfo, Wire.UpsertCloudProfileRequest?> edit,
        Func<Wire.CloudProfileInfo, CloudEditResult> verify, CancellationToken token)
    {
        if (isolated || viewer) throw new InvalidOperationException("Cloud account changes are disabled for this session.");
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closingToken);
        var ct = linked.Token;
        ct.ThrowIfCancellationRequested();
        async Task<Wire.CloudProfileInfo?> Read()
        {
            using var call = client.GetCloudProfilesAsync(new Wire.GetCloudProfilesRequest(),
                deadline: DateTime.UtcNow.AddSeconds(15), cancellationToken: ct);
            return (await call.ResponseAsync.ConfigureAwait(false)).Profiles.FirstOrDefault(p => p.Name == name);
        }
        try
        {
            if (await Read().ConfigureAwait(false) is not { } current || edit(current) is not { } request)
                return CloudEditResult.Changed;
            using var call = client.UpsertCloudProfileAsync(request,
                deadline: DateTime.UtcNow.AddSeconds(15), cancellationToken: ct);
            var response = await call.ResponseAsync.ConfigureAwait(false);
            if (!response.Ok) return CloudEditResult.Rejected;
            if (await Read().ConfigureAwait(false) is not { } saved) return CloudEditResult.Changed;
            var result = verify(saved);
            return result == CloudEditResult.Saved && response.Warning.Length != 0 ? CloudEditResult.NotApplied : result;
        }
        catch (RpcException) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        catch (RpcException) { return CloudEditResult.Unconfirmed; }
    }
}
