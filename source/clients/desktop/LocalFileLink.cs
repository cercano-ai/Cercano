namespace Cercano.Desktop;

/// A hostless file URI, never a shell argument or a network location.
internal static class LocalFileLink
{
    internal static string? PathFromUri(string reference)
    {
        if (!reference.StartsWith("file:///", StringComparison.OrdinalIgnoreCase) || reference.Length > 4096 ||
            reference.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '\\' or '?' or '#')) return null;
        var windows = OperatingSystem.IsWindows();
        var raw = reference[8..].Split('/');
        var parts = new string[raw.Length];
        for (var i = 0; i < raw.Length; i++)
        {
            // Check components before URI normalization can erase traversal or decode separators.
            var part = Uri.UnescapeDataString(raw[i]);
            if (windows && i == 0 && part.Length == 2 && char.IsAsciiLetter(part[0]) && part[1] == ':')
            {
                parts[i] = part;
                continue;
            }
            if (part.Length == 0 || part[^1] is '.' or ' ' ||
                part.Any(c => char.IsControl(c) || c is '/' or '\\' or ':' or '?' or '#' or '%' or '~')) return null;
            if (windows && i == 0) return null;
            parts[i] = part;
        }
        if (windows && parts.Length < 2) return null;
        return (windows ? "" : "/") + string.Join(Path.DirectorySeparatorChar, parts);
    }

    internal static string ExplicitPath(string path) =>
        // macOS exposes its system temp directory through this fixed alias. Do not
        // resolve arbitrary links; the normal no-follow walk starts at /private.
        OperatingSystem.IsMacOS() && path.StartsWith("/tmp/", StringComparison.Ordinal) ? "/private" + path : path;
}
