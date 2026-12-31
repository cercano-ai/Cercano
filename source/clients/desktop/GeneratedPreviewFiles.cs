namespace Cercano.Desktop;

/// Builds an immutable, bounded snapshot of generated preview files from an explicit
/// list of preauthorized workspace-relative names, then hands it to GeneratedPreviewPolicy.
/// Authority comes only from the caller's declared names: page content is never parsed,
/// so references inside HTML/CSS cannot widen the set. Files are read once, offline, via
/// the no-follow workspace reader; later disk changes do not affect the snapshot.
internal static class GeneratedPreviewFiles
{
    internal static Task<GeneratedPreviewPolicy?> CreatePolicyAsync(string workspace, IReadOnlyCollection<string> authorizedNames,
        string entryPath, GeneratedPreviewLimits? limits, CancellationToken token) =>
        Task.Run(() => TryCreatePolicy(workspace, authorizedNames, entryPath, limits, token, out var policy, out _) ? policy : null, token);

    /// Returns false with a reason on any refusal; the whole snapshot fails closed.
    internal static bool TryCreatePolicy(string workspace, IReadOnlyCollection<string> authorizedNames, string entryPath,
        GeneratedPreviewLimits? limits, CancellationToken token, out GeneratedPreviewPolicy? policy, out string reason)
    {
        policy = null;
        if (!TryReadSnapshot(workspace, authorizedNames, entryPath, limits, token, out var snapshot, out reason)) return false;
        try
        {
            policy = new GeneratedPreviewPolicy(snapshot!, entryPath, limits);
        }
        catch (ArgumentException error)
        {
            reason = error.Message;
            return false;
        }
        reason = "Snapshot created.";
        return true;
    }

    internal static bool TryReadSnapshot(string workspace, IReadOnlyCollection<string> authorizedNames, string entryPath,
        GeneratedPreviewLimits? limits, CancellationToken token, out IReadOnlyDictionary<string, byte[]>? snapshot, out string reason)
    {
        snapshot = null;
        limits ??= new GeneratedPreviewLimits();
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux() && !OperatingSystem.IsWindows())
            return Fail("Generated previews are not supported on this platform.", out reason);
        if (string.IsNullOrEmpty(workspace) || authorizedNames is null || authorizedNames.Count == 0)
            return Fail("No authorized preview files.", out reason);
        if (authorizedNames.Count > limits.MaxResources) return Fail("Too many preview files.", out reason);

        // Case-insensitive uniqueness: on case-folding filesystems two spellings alias one file.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in authorizedNames)
        {
            if (!IsAllowedName(name)) return Fail($"Preview file name is not allowed: {name}", out reason);
            if (!seen.Add(name)) return Fail($"Duplicate preview file: {name}", out reason);
        }
        if (entryPath is null || !authorizedNames.Contains(entryPath, StringComparer.Ordinal) ||
            GeneratedPreviewPolicy.MimeFor(entryPath) != "text/html")
            return Fail("Entry must be a declared HTML file.", out reason);

        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        long total = 0;
        foreach (var name in authorizedNames)
        {
            token.ThrowIfCancellationRequested();
            var budget = Math.Min(limits.MaxResourceBytes, limits.MaxTotalBytes - total);
            var bytes = WorkspaceDocument.ReadRegularFileBytes(workspace, name, budget, token);
            if (bytes is null) return Fail($"Preview file is missing, unsafe or too large: {name}", out reason);
            total += bytes.Length;
            files.Add(name, bytes);
        }
        snapshot = files;
        reason = "";
        return true;
    }

    private static bool IsAllowedName(string? name) =>
        GeneratedPreviewPolicy.IsValidResourcePath(name) &&
        name!.Split('/').All(WorkspaceDocument.IsSafeComponent) &&
        GeneratedPreviewPolicy.MimeFor(name) is not null;

    private static bool Fail(string message, out string reason)
    {
        reason = message;
        return false;
    }
}
