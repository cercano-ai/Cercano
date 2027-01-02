using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Cercano.Desktop;

public static class ImagePaste
{
    private const int MaxFileBytes = 20 << 20;
    private const int MaxTotalBytes = 32 << 20;
    private const int MaxFiles = 16;

    /// <summary>Returns inline images only if the entire paste is a list of local image paths.</summary>
    public static Task<IReadOnlyList<SavedBlock>> ReadAsync(string text, CancellationToken token) =>
        Task.Run(() => ReadFilesCoreAsync(ParsePaths(text, token) ?? [], token), token);

    /// <summary>Reads up to 16 local image paths as supplied, returning no blocks if any path fails validation.</summary>
    public static Task<IReadOnlyList<SavedBlock>> ReadFilesAsync(IReadOnlyList<string> paths, CancellationToken token) =>
        Task.Run(() => ReadFilesCoreAsync(paths, token), token);

    private static async Task<IReadOnlyList<SavedBlock>> ReadFilesCoreAsync(IReadOnlyList<string> paths, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var count = paths.Count;
            if (count is 0 or > MaxFiles)
                return [];

            // Reject non-local path syntax for the whole list before touching the filesystem.
            var fullPaths = new string[count];
            for (var i = 0; i < count; i++)
            {
                var path = paths[i];
                if (string.IsNullOrEmpty(path) || !IsLocalPath(path))
                    return [];
                var fullPath = Path.GetFullPath(path);
                if (!IsLocalPath(fullPath))
                    return [];
                fullPaths[i] = fullPath;
            }

            var blocks = new List<SavedBlock>(count);
            var remaining = MaxTotalBytes;
            foreach (var path in fullPaths)
            {
                token.ThrowIfCancellationRequested();
                if (remaining <= 0)
                    return [];
                var block = await ReadImageCoreAsync(OpenRegularFile(path), Math.Min(MaxFileBytes, remaining), token)
                    .ConfigureAwait(false);
                if (block is null)
                    return [];
                blocks.Add(block);
                remaining -= block.Data!.Length;
            }
            token.ThrowIfCancellationRequested();
            return blocks.AsReadOnly();
        }
        catch (Exception ex) when (IsImageReadError(ex))
        {
            token.ThrowIfCancellationRequested();
            return [];
        }
    }

    // The caller supplies a regular-file opener; validate and decode from that handle,
    // never by reopening its path after the caller's traversal.
    internal static Task<SavedBlock?> ReadImageAsync(Func<SafeFileHandle?> open, CancellationToken token) =>
        Task.Run(async () =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                var block = await ReadImageCoreAsync(open(), MaxFileBytes, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return block;
            }
            catch (Exception ex) when (IsImageReadError(ex))
            {
                token.ThrowIfCancellationRequested();
                return null;
            }
        }, token);

    private static bool IsImageReadError(Exception ex) => ex is IOException or InvalidDataException or
        UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException or
        DllNotFoundException or EntryPointNotFoundException or InvalidOperationException;

    private static async Task<SavedBlock?> ReadImageCoreAsync(SafeFileHandle? handle, int limit, CancellationToken token)
    {
        var data = ReadFile(handle, limit, token);
        if (data is null || Sniff(data) is not { } mediaType)
            return null;

        using var thumbnail = await ImageDecoder.DecodeAsync(data, mediaType, thumbnail: true, token)
            .ConfigureAwait(false);
        return new("", mediaType, data);
    }

    private static List<string>? ParsePaths(string text, CancellationToken token)
    {
        var paths = new List<string>();
        var part = new StringBuilder();
        var quote = '\0';
        var windows = OperatingSystem.IsWindows();
        text = text.Trim();
        for (var i = 0; i < text.Length; i++)
        {
            if ((i & 4095) == 0)
                token.ThrowIfCancellationRequested();
            var c = text[i];
            if (quote != '\0')
            {
                if (c == quote)
                    quote = '\0';
                else
                    part.Append(c);
            }
            else if (part.Length == 0 && IsNetworkPrefix(text.AsSpan(i)))
            {
                // Do not let shell unescaping turn a UNC prefix into a local-looking path.
                return null;
            }
            else if (c is '\'' or '"')
                quote = c;
            else if (c == '\\' && i + 1 < text.Length &&
                (!windows || IsPasteSpace(text[i + 1]) || text[i + 1] is '\'' or '"'))
                part.Append(text[++i]);
            else if (IsPasteSpace(c))
            {
                if (!Flush())
                    return null;
            }
            else
                part.Append(c);
        }
        return quote == '\0' && Flush() ? paths : null;

        bool Flush()
        {
            if (part.Length == 0)
                return true;
            if (paths.Count == MaxFiles)
                return false;
            // Pasted text must not resolve relative to the app's working directory.
            var path = part.ToString();
            if (!Path.IsPathFullyQualified(path))
                return false;
            paths.Add(path);
            part.Clear();
            return true;
        }
    }

    private static bool IsPasteSpace(char c) => c is ' ' or '\t' or '\r' or '\n';
    private static bool IsSeparator(char c) => c is '/' or '\\';
    private static bool IsNetworkPrefix(ReadOnlySpan<char> path) =>
        path.Length >= 2 && IsSeparator(path[0]) && IsSeparator(path[1]);

    private static bool IsLocalPath(string path)
    {
        if (IsNetworkPrefix(path) || path.Contains('\0'))
            return false;

        var colon = path.IndexOf(':');
        if (OperatingSystem.IsWindows())
        {
            // Don't resolve drive-relative paths or alternate data streams.
            return colon < 0 || (colon == 1 && char.IsAsciiLetter(path[0]) && path.Length >= 3 &&
                IsSeparator(path[2]) && path.IndexOf(':', 2) < 0);
        }

        // A URI scheme is an ASCII letter followed by letters, digits, '+', '-' or '.'.
        if (colon <= 0 || !char.IsAsciiLetter(path[0]))
            return true;
        for (var i = 1; i < colon; i++)
            if (!char.IsAsciiLetterOrDigit(path[i]) && path[i] is not ('+' or '-' or '.'))
                return true;
        return false;
    }

    internal static byte[]? ReadFile(SafeFileHandle? opened, int limit, CancellationToken token)
    {
        using var handle = opened;
        if (handle is null)
            return null;
        using var stream = new FileStream(handle, FileAccess.Read, bufferSize: 1);
        var length = stream.Length;
        if (length <= 0 || length > limit)
            return null;

        var data = new byte[(int)length];
        for (var offset = 0; offset < data.Length;)
        {
            token.ThrowIfCancellationRequested();
            var count = Math.Min(64 * 1024, data.Length - offset);
            stream.ReadExactly(data.AsSpan(offset, count));
            offset += count;
        }
        // Do not read more than the budget, or accept a prefix of a growing file.
        return stream.Length == length ? data : null;
    }

    private static string? Sniff(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]))
            return "image/png";
        if (data.StartsWith((ReadOnlySpan<byte>)[0xff, 0xd8, 0xff]))
            return "image/jpeg";
        if (data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8))
            return "image/gif";
        if (data.Length >= 16 && data.StartsWith("RIFF"u8) && data[8..].StartsWith("WEBPVP8"u8))
            return "image/webp";
        return null;
    }

    private static SafeFileHandle? OpenRegularFile(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var root = Path.GetPathRoot(path)!;
            if (new DriveInfo(root).DriveType is DriveType.Network or DriveType.Unknown or DriveType.NoRootDirectory)
                return null;

            // Check each prefix before traversing it: junctions and symlinks may redirect off-drive.
            var prefix = root;
            foreach (var part in path[root.Length..].Split(Path.DirectorySeparatorChar))
            {
                if (IsWindowsDeviceName(part))
                    return null;
                prefix = Path.Combine(prefix, part);
                if ((File.GetAttributes(prefix) & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                    return null;
            }
            if ((File.GetAttributes(path) & FileAttributes.Directory) != 0)
                return null;

            var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (GetFileType(handle) == 1) // FILE_TYPE_DISK
                return handle;
            handle.Dispose();
            return null;
        }

        var mac = OperatingSystem.IsMacOS();
        if (!mac && !OperatingSystem.IsLinux())
            return null;
        if (!IsRegularUnix(path, -1, mac))
            return null;

        // O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC. Non-blocking open prevents a swapped-in
        // FIFO from hanging a worker; verify the descriptor before reading any bytes.
        var fd = UnixOpen(path, mac ? 0x100 | 0x4 | 0x1000000 : 0x20000 | 0x800 | 0x80000);
        if (fd < 0)
            return null;
        var unixHandle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
        try
        {
            if (IsRegularUnix(path, fd, mac))
                return unixHandle;
        }
        catch
        {
            unixHandle.Dispose();
            throw;
        }
        unixHandle.Dispose();
        return null;
    }

    private static bool IsWindowsDeviceName(string part)
    {
        var name = part.AsSpan().TrimEnd(' ');
        var dot = name.IndexOf('.');
        if (dot >= 0)
            name = name[..dot].TrimEnd(' ');
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        return name.Equals("CON", comparison) || name.Equals("PRN", comparison) ||
            name.Equals("AUX", comparison) || name.Equals("NUL", comparison) ||
            name.Equals("CONIN$", comparison) || name.Equals("CONOUT$", comparison) ||
            (name.Length == 4 && (name[..3].Equals("COM", comparison) || name[..3].Equals("LPT", comparison)) &&
             (char.IsAsciiDigit(name[3]) || name[3] is '¹' or '²' or '³'));
    }

    private static bool IsRegularUnix(string path, int fd, bool mac)
    {
        const int typeMask = 0xf000, regularFile = 0x8000;
        FileStatus status;
        if (mac)
        {
            var inode64 = RuntimeInformation.ProcessArchitecture == Architecture.X64;
            var result = fd < 0
                ? (inode64 ? DarwinLStat64(path, out status) : DarwinLStat(path, out status))
                : (inode64 ? DarwinFStat64(fd, out status) : DarwinFStat(fd, out status));
            return result == 0 && (status.DarwinMode & typeMask) == regularFile;
        }
        const int atCurrentDirectory = -100, noFollow = 0x100, emptyPath = 0x1000;
        const uint statxType = 1;
        var ok = fd < 0
            ? LinuxStatX(atCurrentDirectory, path, noFollow, statxType, out status)
            : LinuxStatX(fd, "", emptyPath, statxType, out status);
        return ok == 0 && (status.LinuxMask & statxType) != 0 && (status.LinuxMode & typeMask) == regularFile;
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct FileStatus
    {
        [FieldOffset(4)] public ushort DarwinMode;
        [FieldOffset(0)] public uint LinuxMask;
        [FieldOffset(28)] public ushort LinuxMode;
    }

    [DllImport("libc", EntryPoint = "lstat")]
    private static extern int DarwinLStat(string path, out FileStatus status);
    [DllImport("libc", EntryPoint = "lstat$INODE64")]
    private static extern int DarwinLStat64(string path, out FileStatus status);
    [DllImport("libc", EntryPoint = "fstat")]
    private static extern int DarwinFStat(int fd, out FileStatus status);
    [DllImport("libc", EntryPoint = "fstat$INODE64")]
    private static extern int DarwinFStat64(int fd, out FileStatus status);
    [DllImport("libc", EntryPoint = "statx")]
    private static extern int LinuxStatX(int directory, string path, int flags, uint mask, out FileStatus status);
    [DllImport("libc", EntryPoint = "open")]
    private static extern int UnixOpen(string path, int flags);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetFileType(SafeFileHandle handle);
}
