namespace Cercano.Desktop;

// Pure routing decision for a future explicit activation. Does not open a URL.
internal sealed record BrowserRoute(Uri Destination, bool External)
{
    internal static Uri? Origin(Uri site)
    {
        var validated = WorkspaceViewModel.PreviewHttps(site.OriginalString);
        if (validated is null || validated.Port == 0) return null;
        return new UriBuilder(Uri.UriSchemeHttps, validated.IdnHost,
            validated.IsDefaultPort ? -1 : validated.Port).Uri;
    }

    internal static BrowserRoute? Decide(string link, string owner, string selected, bool activated,
        bool currentRow, bool externalRequested = false)
    {
        if (!activated || !currentRow || string.IsNullOrWhiteSpace(owner) || owner != selected) return null;
        var target = WorkspaceViewModel.PreviewHttps(link);
        return target != null && Origin(target) != null ? new(target, externalRequested) : null;
    }
}

public sealed partial class WorkspaceViewModel
{
    internal static Uri? PreviewHttps(string text) => TryGetHttpsLink(text);
}
