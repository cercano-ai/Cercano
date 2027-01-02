using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace Cercano.Desktop;

/// <summary>One saved mute: what is needed to tell when the chat runs again. No titles or message text.</summary>
internal sealed record SavedMute(string Id, bool Listed = false, string? Epoch = null, ulong? Generation = null, string[]? Requests = null);

/// <summary>
/// Device-local record of muted chats, by hashed navigation scope (never the agent's address) and
/// conversation ID. A sibling of chat-navigation.json, so that file's format is unchanged.
/// </summary>
internal sealed class AttentionMuteStore
{
    internal const string FileName = "attention-mutes.json";
    internal const int ChatLimit = 500;
    internal const int RequestLimit = 64;
    private readonly object gate = new();
    private readonly string path;
    private Dictionary<string, SavedMute[]> scopes;

    internal AttentionMuteStore(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("Use an absolute path.", nameof(path));
        this.path = Path.GetFullPath(path);
        scopes = Load(this.path);
    }

    internal IReadOnlyList<SavedMute> Get(string scope)
    {
        lock (gate) return scopes.GetValueOrDefault(scope, []);
    }

    /// <summary>Replaces one scope's mutes; other scopes are untouched.</summary>
    internal void Set(string scope, IEnumerable<SavedMute> mutes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        var next = Normalize(mutes);
        lock (gate)
        {
            var previous = scopes.GetValueOrDefault(scope, []);
            if (previous.SequenceEqual(next, SavedMuteComparer.Instance)) return;
            var updated = new Dictionary<string, SavedMute[]>(scopes, StringComparer.Ordinal);
            if (next.Length == 0) updated.Remove(scope);
            else updated[scope] = next;
            Save(updated);
            scopes = updated;
        }
    }

    private static SavedMute[] Normalize(IEnumerable<SavedMute?>? mutes) => (mutes ?? [])
        .Where(m => m != null && !string.IsNullOrWhiteSpace(m.Id)).DistinctBy(m => m!.Id, StringComparer.Ordinal)
        .TakeLast(ChatLimit)
        .Select(m => m! with
        {
            Epoch = m!.Generation == null ? null : m.Epoch ?? "",
            Requests = (m.Requests ?? []).Where(r => !string.IsNullOrEmpty(r)).Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal).TakeLast(RequestLimit).ToArray()
        }).ToArray();

    private static Dictionary<string, SavedMute[]> Load(string path)
    {
        var result = new Dictionary<string, SavedMute[]>(StringComparer.Ordinal);
        try
        {
            using var input = File.OpenRead(path);
            if (input.Length > 4 * 1024 * 1024) return result;
            var saved = JsonSerializer.Deserialize<Dictionary<string, SavedMute?[]?>>(input);
            foreach (var (scope, mutes) in saved ?? [])
                if (!string.IsNullOrWhiteSpace(scope) && Normalize(mutes) is { Length: > 0 } loaded) result[scope] = loaded;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException or
                                   UnauthorizedAccessException or IOException or NotSupportedException)
        {
            result.Clear(); // unreadable optional state: announce requests rather than fail
        }
        return result;
    }

    private void Save(Dictionary<string, SavedMute[]> updated)
    {
        var directory = Path.GetDirectoryName(path)!;
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        // A sibling temporary file makes the replacement a same-filesystem rename.
        var temporary = Path.Combine(directory, $".attention-mutes-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var output = CreatePrivateFile(temporary))
            {
                JsonSerializer.Serialize(output, updated);
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    private static FileStream CreatePrivateFile(string path)
    {
        if (!OperatingSystem.IsWindows())
            return new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            });
        using var identity = WindowsIdentity.GetCurrent();
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None,
            bufferSize: 4096, FileOptions.None, security);
    }

    private sealed class SavedMuteComparer : IEqualityComparer<SavedMute>
    {
        public static readonly SavedMuteComparer Instance = new();
        public bool Equals(SavedMute? x, SavedMute? y) => x != null && y != null && x.Id == y.Id && x.Listed == y.Listed &&
            x.Epoch == y.Epoch && x.Generation == y.Generation && (x.Requests ?? []).SequenceEqual(y.Requests ?? []);
        public int GetHashCode(SavedMute m) => StringComparer.Ordinal.GetHashCode(m.Id);
    }
}
