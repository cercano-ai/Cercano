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
    internal static async Task<SavedBlock?> ReadAsync(string folder, string reference, CancellationToken token)
    {
        if (!IsLocalReference(reference) || !Path.IsPathFullyQualified(folder)) return null;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var full = Path.GetFullPath(Path.Combine(root, reference));
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return null;
        // The attachment reader refuses a symlinked file; also refuse symlinked
        // folders between the working folder and the file so nothing escapes it.
        if (await Task.Run(() => HasLinkedFolder(root, full), token).ConfigureAwait(false)) return null;
        var blocks = await ImagePaste.ReadFilesAsync([full], token).ConfigureAwait(false);
        return blocks.Count == 1 ? blocks[0] : null;
    }

    private static bool HasLinkedFolder(string root, string full)
    {
        try
        {
            for (var dir = Path.GetDirectoryName(full); dir != null && dir.Length > root.Length; dir = Path.GetDirectoryName(dir))
                if (new DirectoryInfo(dir).LinkTarget != null) return true;
            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
    }
}
