using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Cercano.Desktop;

/// <summary>A bounded, local-only text preview from the chat's explicit work directory.</summary>
internal sealed record WorkspaceDocument(string Path, string Text, int? Line, bool IsMarkdown)
{
    private const int MaxBytes = 256 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".log", ".csv", ".tsv", ".rst", ".adoc", ".tex",
        ".cs", ".fs", ".fsx", ".vb", ".c", ".h", ".cc", ".cpp", ".hpp", ".go", ".rs",
        ".java", ".kt", ".kts", ".swift", ".m", ".mm", ".py", ".rb", ".php", ".lua",
        ".js", ".jsx", ".mjs", ".cjs", ".ts", ".tsx", ".vue", ".svelte", ".dart", ".sql",
        ".sh", ".bash", ".zsh", ".fish", ".ps1", ".bat", ".cmd",
        ".html", ".htm", ".css", ".scss", ".sass", ".less", ".xml", ".xaml", ".axaml",
        ".json", ".jsonc", ".yaml", ".yml", ".toml", ".ini", ".conf", ".cfg", ".properties",
        ".editorconfig", ".gitignore", ".gitattributes", ".csproj", ".fsproj", ".sln", ".slnx",
        ".props", ".targets", ".gradle", ".cmake", ".proto", ".graphql", ".diff", ".patch"
    };

    internal static Task<WorkspaceDocument?> ReadAsync(string folder, string reference, CancellationToken token) =>
        Task.Run(() => Read(folder, reference, token), token);

    internal static Task<WorkspaceDocument?> ReadExplicitAsync(string path, CancellationToken token) =>
        Task.Run(() => Read("", System.IO.Path.GetFileName(path), token, path), token);

    private static WorkspaceDocument? Read(string folder, string reference, CancellationToken token, string? path = null)
    {
        if (!TryParse(reference, out var relative, out var line, out var markdown)) return null;
        try
        {
            using var handle = path == null ? OpenRegularFile(folder, relative, token) : OpenAbsoluteFile(path, token);
            if (handle is null) return null;
            var bytes = ReadBounded(handle, MaxBytes, token);
            if (bytes is null) return null;

            var content = bytes.AsSpan();
            if (content.StartsWith("\uFEFF"u8)) content = content[3..];
            var text = StrictUtf8.GetString(content);
            foreach (var c in text)
                if (char.IsControl(c) && c is not ('\t' or '\r' or '\n')) return null;
            return new WorkspaceDocument(relative, text, line, markdown);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or System.Security.SecurityException or DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// Reads a whole regular file of at most maxBytes, rejecting growth or shrinkage during the read.
    private static byte[]? ReadBounded(SafeFileHandle handle, long maxBytes, CancellationToken token)
    {
        using var stream = new FileStream(handle, FileAccess.Read, bufferSize: 1);
        var length = stream.Length;
        if (length < 0 || length > maxBytes || length > Array.MaxLength) return null;
        var bytes = new byte[(int)length];
        for (var offset = 0; offset < bytes.Length;)
        {
            token.ThrowIfCancellationRequested();
            var count = Math.Min(16 * 1024, bytes.Length - offset);
            stream.ReadExactly(bytes.AsSpan(offset, count));
            offset += count;
        }
        token.ThrowIfCancellationRequested();
        if (stream.ReadByte() != -1 || stream.Length != length) return null;
        return bytes;
    }

    /// Reads raw bytes of one workspace-relative regular file with the same no-follow walk
    /// as previews. Also refuses hard-linked files, which would alias content outside the
    /// declared name. Returns null on any refusal or I/O failure; cancellation propagates.
    internal static byte[]? ReadRegularFileBytes(string folder, string relative, long maxBytes, CancellationToken token)
    {
        if (maxBytes < 0) return null;
        try
        {
            using var handle = OpenRegularFile(folder, relative, token);
            if (handle is null || !HasSingleLink(handle)) return null;
            return ReadBounded(handle, maxBytes, token);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or System.Security.SecurityException or DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    private static bool HasSingleLink(SafeFileHandle handle)
    {
        if (OperatingSystem.IsWindows())
            return GetStandardInfo(handle, 1, out StandardInfo info, (uint)Marshal.SizeOf<StandardInfo>()) &&
                info.NumberOfLinks == 1;
        var fd = (int)handle.DangerousGetHandle();
        FileStatus status;
        if (OperatingSystem.IsMacOS())
        {
            var result = RuntimeInformation.ProcessArchitecture == Architecture.X64
                ? DarwinFStat64(fd, out status) : DarwinFStat(fd, out status);
            GC.KeepAlive(handle);
            return result == 0 && status.DarwinLinks == 1;
        }
        if (!OperatingSystem.IsLinux()) return false;
        const uint statxNlink = 4;
        var ok = LinuxStatX(fd, "", 0x1000, statxNlink, out status) == 0; // AT_EMPTY_PATH
        GC.KeepAlive(handle);
        return ok && (status.LinuxMask & statxNlink) != 0 && status.LinuxLinks == 1;
    }

    /// Opens a regular file without following links in the workspace path or the relative path.
    internal static SafeFileHandle? OpenRegularFile(string folder, string relative, CancellationToken token)
    {
        var windows = OperatingSystem.IsWindows();
        char[] separators = windows ? ['/', '\\'] : ['/'];
        // Don't let normalization erase a component that the no-follow walk should inspect.
        if (folder.Length > 4096 || folder.Split(separators).Any(p => p is "." or "..") || relative.Length > 4096)
            return null;
        var parts = relative.Split(separators);
        if (parts.Any(p => p is "" or "." or ".." || p.Contains('\0'))) return null;

        // ResolveFolder normally falls back to the process directory; previews must not.
        var (root, explicitFolder) = AgentSession.ResolveFolder(folder);
        if (!explicitFolder) return null;
        var volume = System.IO.Path.GetPathRoot(root)!;
        if (root.Length <= volume.Length) return null; // A filesystem root isn't a workspace.
        var rootParts = root[volume.Length..].Split(System.IO.Path.DirectorySeparatorChar);
        var pathParts = rootParts.Concat(parts).ToArray();
        return OpenParts(volume, pathParts, token);
    }

    // Only for an explicit click, after LocalFileLink validated each URI component.
    internal static SafeFileHandle? OpenAbsoluteFile(string path, CancellationToken token)
    {
        var volume = System.IO.Path.GetPathRoot(path);
        if (!System.IO.Path.IsPathFullyQualified(path) || string.IsNullOrEmpty(volume) || path.Length <= volume.Length)
            return null;
        var parts = path[volume.Length..].Split(System.IO.Path.DirectorySeparatorChar);
        if (parts.Any(p => p is "" or "." or ".." || p.Any(char.IsControl))) return null;
        return OpenParts(volume, parts, token);
    }

    private static SafeFileHandle? OpenParts(string volume, string[] parts, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return OperatingSystem.IsWindows() ? OpenWindows(volume, parts) : OpenUnix(parts, token);
    }

    private static bool TryParse(string reference, out string relative, out int? line, out bool markdown)
    {
        relative = "";
        line = null;
        markdown = false;
        if (reference.Length is 0 or > 4096) return false;

        var path = reference.AsSpan();
        var hash = path.IndexOf('#');
        var colon = path.IndexOf(':');
        if (hash >= 0)
        {
            if (colon >= 0) return false;
            var anchor = path[(hash + 1)..];
            if (anchor.IsEmpty || anchor[0] != 'L') return false;
            var dash = anchor.IndexOf('-');
            if (!TryLine(dash < 0 ? anchor[1..] : anchor[1..dash], out var start)) return false;
            if (dash >= 0 && (anchor.Length <= dash + 2 || anchor[dash + 1] != 'L' ||
                !TryLine(anchor[(dash + 2)..], out var end) || end < start)) return false;
            line = start;
            path = path[..hash];
        }
        else if (colon >= 0)
        {
            if (!TryLine(path[(colon + 1)..], out var start)) return false;
            line = start;
            path = path[..colon];
        }

        // Like reply images, accept literal relative paths only: no URI decoding,
        // shell expansion, rooted paths, or dot components. Reserve Windows aliases
        // on all platforms so the same reference cannot resolve differently there.
        relative = path.ToString().Replace('\\', '/');
        if (relative.IndexOfAny([':', '?', '#', '%', '~', '<', '>', '|', '*', '"']) >= 0 ||
            relative.Split('/').Any(p => !IsSafeComponent(p) || p.Any(char.IsControl))) return false;
        var extension = System.IO.Path.GetExtension(relative);
        markdown = extension.Equals(".md", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".markdown", StringComparison.OrdinalIgnoreCase);
        return markdown || TextExtensions.Contains(extension);
    }

    private static bool TryLine(ReadOnlySpan<char> digits, out int line) =>
        int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out line) && line > 0 &&
        digits.IndexOfAnyExceptInRange('0', '9') < 0;

    internal static bool IsSafeComponent(string part)
    {
        if (part.Length == 0 || part[^1] is '.' or ' ') return false;
        var name = part.AsSpan();
        var dot = name.IndexOf('.');
        if (dot >= 0) name = name[..dot].TrimEnd(' ');
        const StringComparison cmp = StringComparison.OrdinalIgnoreCase;
        return !(name.Equals("CON", cmp) || name.Equals("PRN", cmp) || name.Equals("AUX", cmp) ||
            name.Equals("NUL", cmp) || name.Equals("CONIN$", cmp) || name.Equals("CONOUT$", cmp) ||
            (name.Length == 4 && (name[..3].Equals("COM", cmp) || name[..3].Equals("LPT", cmp)) &&
                (char.IsAsciiDigit(name[3]) || name[3] is '¹' or '²' or '³')));
    }

    private static SafeFileHandle? OpenUnix(string[] parts, CancellationToken token)
    {
        var mac = OperatingSystem.IsMacOS();
        if (!mac && !OperatingSystem.IsLinux()) return null;
        var arm = RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64;
        var directory = mac ? 0x100000 : arm ? 0x4000 : 0x10000; // O_DIRECTORY
        var noFollow = mac ? 0x100 : arm ? 0x8000 : 0x20000; // O_NOFOLLOW
        var flags = noFollow | (mac ? 0x4 | 0x1000000 : 0x800 | 0x80000); // O_NONBLOCK | O_CLOEXEC
        var fd = UnixOpen("/", directory | flags);
        if (fd < 0) return null;
        try
        {
            // Pin each directory before opening its child. A separate path-based
            // symlink check would race a rename between the check and the open.
            foreach (var part in parts.AsSpan()[..^1])
            {
                token.ThrowIfCancellationRequested();
                var next = UnixOpenAt(fd, part, directory | flags);
                if (next < 0) return null;
                UnixClose(fd);
                fd = next;
            }
            var leaf = parts[^1];
            if (!IsRegularUnix(fd, leaf, mac)) return null;
            var file = UnixOpenAt(fd, leaf, flags);
            if (file < 0) return null;
            try
            {
                // Verify the actual opened object as well; O_NONBLOCK means a
                // swapped-in FIFO cannot hang the worker before this check.
                if (!IsRegularUnix(file, null, mac)) return null;
                var handle = new SafeFileHandle((IntPtr)file, ownsHandle: true);
                file = -1;
                return handle;
            }
            finally { if (file >= 0) UnixClose(file); }
        }
        finally { UnixClose(fd); }
    }

    private static bool IsRegularUnix(int fd, string? leaf, bool mac)
    {
        const int typeMask = 0xf000, regular = 0x8000;
        FileStatus status;
        if (mac)
        {
            var inode64 = RuntimeInformation.ProcessArchitecture == Architecture.X64;
            var result = leaf is null
                ? (inode64 ? DarwinFStat64(fd, out status) : DarwinFStat(fd, out status))
                : (inode64 ? DarwinFStatAt64(fd, leaf, out status, 0x20) : DarwinFStatAt(fd, leaf, out status, 0x20));
            return result == 0 && (status.DarwinMode & typeMask) == regular;
        }
        const uint statxType = 1;
        return LinuxStatX(fd, leaf ?? "", leaf is null ? 0x1000 : 0x100, statxType, out status) == 0 &&
            (status.LinuxMask & statxType) != 0 && (status.LinuxMode & typeMask) == regular;
    }

    private static SafeFileHandle? OpenWindows(string volume, string[] parts)
    {
        if (volume.Length != 3 || !char.IsAsciiLetter(volume[0]) || volume[1..] != ":\\" ||
            new DriveInfo(volume).DriveType is DriveType.Network or DriveType.Unknown or DriveType.NoRootDirectory ||
            parts.Any(p => !IsSafeComponent(p) || p.IndexOfAny([':', '?', '<', '>', '|', '*', '"']) >= 0))
            return null;
        const uint traverseAndReadAttributes = 0x20 | 0x80, shareAll = 7, openExisting = 3;
        const uint backupSemantics = 0x02000000, openReparsePoint = 0x00200000;
        using var root = CreateFileW(volume, traverseAndReadAttributes, shareAll, IntPtr.Zero,
            openExisting, backupSemantics | openReparsePoint, IntPtr.Zero);
        if (root.IsInvalid || !IsOrdinaryDiskObject(root, directory: true)) return null;

        // Open relative to the drive handle with OBJ_DONT_REPARSE, so junctions
        // and other reparse points anywhere in the walk cannot redirect the open.
        var path = string.Join('\\', parts);
        var name = new UnicodeString { Length = (ushort)(path.Length * 2), MaximumLength = (ushort)((path.Length + 1) * 2) };
        var namePointer = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
        try
        {
            name.Buffer = Marshal.StringToHGlobalUni(path);
            Marshal.StructureToPtr(name, namePointer, false);
            var attributes = new ObjectAttributes
            {
                Length = Marshal.SizeOf<ObjectAttributes>(), Root = root.DangerousGetHandle(),
                Name = namePointer, Attributes = 0x1040 // OBJ_DONT_REPARSE | OBJ_CASE_INSENSITIVE
            };
            var result = NtOpenFile(out var raw, 0x100081, ref attributes, out _, 1, 0x200060);
            GC.KeepAlive(root);
            if (result < 0) return null;
            var handle = new SafeFileHandle(raw, ownsHandle: true);
            try
            {
                if (!handle.IsInvalid && IsOrdinaryDiskObject(handle, directory: false)) return handle;
            }
            catch { handle.Dispose(); throw; }
            handle.Dispose();
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(name.Buffer);
            Marshal.FreeHGlobal(namePointer);
        }
    }

    private static bool IsOrdinaryDiskObject(SafeFileHandle handle, bool directory) =>
        GetFileType(handle) == 1 && GetFileInformationByHandleEx(handle, 9, out var info, 8) &&
        (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0 &&
        ((info.Attributes & FileAttributes.Directory) != 0) == directory;

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct FileStatus
    {
        [FieldOffset(4)] public ushort DarwinMode;
        [FieldOffset(6)] public ushort DarwinLinks;
        [FieldOffset(0)] public uint LinuxMask;
        [FieldOffset(16)] public uint LinuxLinks;
        [FieldOffset(28)] public ushort LinuxMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString { public ushort Length, MaximumLength; public IntPtr Buffer; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public int Length;
        public IntPtr Root, Name;
        public uint Attributes;
        public IntPtr SecurityDescriptor, SecurityQualityOfService;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock { public IntPtr Status, Information; }
    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTagInfo { public FileAttributes Attributes; public uint ReparseTag; }
    [StructLayout(LayoutKind.Sequential)]
    private struct StandardInfo
    {
        public long AllocationSize, EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending, Directory;
    }

    [DllImport("libc", EntryPoint = "open")]
    private static extern int UnixOpen(string path, int flags);
    [DllImport("libc", EntryPoint = "openat")]
    private static extern int UnixOpenAt(int directory, string path, int flags);
    [DllImport("libc", EntryPoint = "close")]
    private static extern int UnixClose(int fd);
    [DllImport("libc", EntryPoint = "fstatat")]
    private static extern int DarwinFStatAt(int fd, string path, out FileStatus status, int flags);
    [DllImport("libc", EntryPoint = "fstatat$INODE64")]
    private static extern int DarwinFStatAt64(int fd, string path, out FileStatus status, int flags);
    [DllImport("libc", EntryPoint = "fstat")]
    private static extern int DarwinFStat(int fd, out FileStatus status);
    [DllImport("libc", EntryPoint = "fstat$INODE64")]
    private static extern int DarwinFStat64(int fd, out FileStatus status);
    [DllImport("libc", EntryPoint = "statx")]
    private static extern int LinuxStatX(int directory, string path, int flags, uint mask, out FileStatus status);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetFileType(SafeFileHandle handle);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass,
        out AttributeTagInfo info, uint size);
    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetStandardInfo(SafeFileHandle handle, int infoClass,
        out StandardInfo info, uint size);
    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtOpenFile(out IntPtr handle, uint access, ref ObjectAttributes attributes,
        out IoStatusBlock status, uint share, uint options);
}
