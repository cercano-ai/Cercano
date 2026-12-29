using Microsoft.Win32.SafeHandles;

namespace Cercano.Desktop;

/// Image references in assistant replies. Automatic reads remain workspace-confined;
/// an outside file URI requires an explicit action on that particular reference.
internal static class ReplyImages
{
    private static readonly string[] Extensions = [".png", ".jpg", ".jpeg", ".gif", ".webp", ".svg"];
    private static bool IsImagePath(string path) => Extensions.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    internal static bool IsImageReference(string reference) => IsLocalReference(reference) ||
        LocalFileLink.PathFromUri(reference) is { } path && IsImagePath(path);

    /// Lexical check only: no I/O. Also used by live-turn automatic preview discovery.
    internal static bool IsLocalReference(string reference)
    {
        if (reference.Length is 0 or > 4096 || reference.IndexOfAny([':', '?', '#', '%', '~']) >= 0 ||
            reference.Any(char.IsControl)) return false;
        if (reference[0] is '/' or '\\' || Path.IsPathRooted(reference)) return false;
        foreach (var part in reference.Split('/', '\\'))
            if (part is "" or "." or "..") return false;
        return IsImagePath(reference);
    }

    internal static string? WorkspacePath(string folder, string reference)
    {
        if (!Path.IsPathFullyQualified(folder)) return null;
        if (IsLocalReference(reference)) return reference;
        if (LocalFileLink.PathFromUri(reference) is not { } path || !IsImagePath(path)) return null;
        // Compare both sides through the fixed macOS /tmp alias, so either spelling matches.
        path = LocalFileLink.ExplicitPath(path);
        var root = LocalFileLink.ExplicitPath(Path.TrimEndingDirectorySeparator(folder));
        if (root == Path.GetPathRoot(root)) return null;
        // Do not normalize the folder before the no-follow walk checks it.
        var prefix = root + Path.DirectorySeparatorChar;
        if (!path.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var relative = path[prefix.Length..];
        return IsLocalReference(relative) ? relative : null;
    }

    internal static Task<SavedBlock?> ReadAsync(string folder, string reference, CancellationToken token,
        bool explicitClick = false)
    {
        var relative = WorkspacePath(folder, reference);
        var absolute = relative == null && explicitClick ? LocalFileLink.PathFromUri(reference) : null;
        if (relative == null && (absolute == null || !IsImagePath(absolute))) return Task.FromResult<SavedBlock?>(null);
        SafeFileHandle? Open() => relative != null ? WorkspaceDocument.OpenRegularFile(LocalFileLink.ExplicitPath(folder), relative, token) :
            WorkspaceDocument.OpenAbsoluteFile(LocalFileLink.ExplicitPath(absolute!), token);
        return (relative ?? absolute!).EndsWith(".svg", StringComparison.OrdinalIgnoreCase) ?
            ReplySvg.ReadAsync(Open, token) : ImagePaste.ReadImageAsync(Open, token);
    }
}
