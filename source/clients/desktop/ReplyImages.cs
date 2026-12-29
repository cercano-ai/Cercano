namespace Cercano.Desktop;

/// <summary>
/// Image references in assistant replies (<c>![alt](path)</c>). Only relative
/// paths to supported raster files inside the chat's working folder resolve;
/// URLs, rooted paths and parent-directory escapes never touch the network or
/// the filesystem and stay literal Markdown.
/// </summary>
internal static class ReplyImages
{
    private static readonly string[] Extensions = [".png", ".jpg", ".jpeg", ".gif", ".webp"];

    /// Lexical check only: no I/O.
    internal static bool IsLocalReference(string reference)
    {
        if (reference.Length == 0 || reference.IndexOfAny([':', '\0', '?', '#', '%', '~']) >= 0) return false;
        if (reference[0] is '/' or '\\' || Path.IsPathRooted(reference)) return false;
        foreach (var part in reference.Split('/', '\\'))
            if (part is "" or "." or "..") return false;
        return Extensions.Any(e => reference.EndsWith(e, StringComparison.OrdinalIgnoreCase));
    }

    /// Resolves a reference inside <paramref name="folder"/> and reads it with the
    /// same validated local reader used for attached images.
    internal static Task<SavedBlock?> ReadAsync(string folder, string reference, CancellationToken token) =>
        IsLocalReference(reference) && Path.IsPathFullyQualified(folder)
            ? ImagePaste.ReadImageAsync(() => WorkspaceDocument.OpenRegularFile(folder, reference, token), token)
            : Task.FromResult<SavedBlock?>(null);
}
