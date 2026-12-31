using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace Cercano.Desktop;

public sealed record ChatNavigationSnapshot(IReadOnlyList<string> Pins, IReadOnlyList<string> Recents)
{
    /// <summary>Project keys the user explicitly unfolded; every other project folder starts folded.</summary>
    public IReadOnlyList<string> ExpandedProjects { get; init; } = [];
}

/// <summary>
/// Device-local sidebar preferences. Share one instance per file within the client.
/// Use a stable, non-secret agent identifier and pass only conversation identifiers.
/// </summary>
public sealed class ChatNavigation
{
    public const int RecentLimit = 20;
    public const int ExpandedLimit = 200;
    private static readonly AgentPreferences Empty = new([], []);
    private readonly object gate = new();
    private readonly string path;
    private Dictionary<string, AgentPreferences> agents;

    public ChatNavigation() : this(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Cercano", "chat-navigation.json")) { }

    /// <param name="path">An absolute file path in a trusted, device-local directory.</param>
    public ChatNavigation(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Path.IsPathFullyQualified(path))
            throw new ArgumentException("Use an absolute navigation preferences path.", nameof(path));
        this.path = Path.GetFullPath(path);
        agents = Load(this.path);
    }

    /// <summary>The preferences file; sibling device-local stores (e.g. the organizer invitation) live beside it.</summary>
    internal string FilePath => path;

    /// <summary>Returns a stable snapshot in pin order and newest-opened-first order.</summary>
    public ChatNavigationSnapshot Get(string agentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        lock (gate)
        {
            var state = agents.GetValueOrDefault(agentId, Empty);
            return new(Array.AsReadOnly(state.Pins), Array.AsReadOnly(state.Recents))
            {
                ExpandedProjects = Array.AsReadOnly(state.Expanded ?? [])
            };
        }
    }

    /// <summary>Call only for an explicit fold or unfold, never for a transient reveal or search.</summary>
    public void SetProjectExpanded(string agentId, string project, bool expanded)
    {
        ArgumentNullException.ThrowIfNull(project); // "" is the "No project" group
        Update(agentId, state =>
        {
            var current = state.Expanded ?? [];
            if (!expanded) return state with { Expanded = Without(current, project) is { Length: > 0 } rest ? rest : null };
            if (current.Contains(project, StringComparer.Ordinal)) return state;
            return state with { Expanded = [..current.TakeLast(ExpandedLimit - 1), project] };
        });
    }

    public void SetPinned(string agentId, string conversationId, bool pinned)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        Update(agentId, state =>
        {
            if (!pinned) return state with { Pins = Without(state.Pins, conversationId) };
            if (state.Pins.Contains(conversationId, StringComparer.Ordinal)) return state;
            return state with { Pins = [..state.Pins, conversationId] };
        });
    }

    /// <summary>Call for a user-initiated open, not for list refresh, restore, pinning, or edits.</summary>
    public void RecordExplicitOpen(string agentId, string conversationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        Update(agentId, state => state with
        {
            Recents = [conversationId, ..state.Recents.Where(id => id != conversationId).Take(RecentLimit - 1)]
        });
    }

    /// <summary>Call after the agent confirms a deletion, even if no full list is available.</summary>
    public void RemoveDeleted(string agentId, string conversationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        Update(agentId, state => state with
        {
            Pins = Without(state.Pins, conversationId), Recents = Without(state.Recents, conversationId)
        });
    }

    /// <summary>Prune both lists using a successful, complete agent inventory, never a filtered or partial page.</summary>
    public void PruneStale(string agentId, IEnumerable<string> existingConversationIds)
    {
        ArgumentNullException.ThrowIfNull(existingConversationIds);
        var existing = new HashSet<string>(existingConversationIds, StringComparer.Ordinal);
        // Project unfolds are keyed by project, not conversation, so they're kept.
        Update(agentId, state => state with
        {
            Pins = [..state.Pins.Where(existing.Contains)], Recents = [..state.Recents.Where(existing.Contains)]
        });
    }

    private static string[] Without(string[] ids, string removed) => [..ids.Where(id => id != removed)];

    private void Update(string agentId, Func<AgentPreferences, AgentPreferences> change)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        lock (gate)
        {
            var previous = agents.GetValueOrDefault(agentId, Empty);
            var next = change(previous);
            if (previous.Pins.SequenceEqual(next.Pins) && previous.Recents.SequenceEqual(next.Recents)
                && (previous.Expanded ?? []).SequenceEqual(next.Expanded ?? [])) return;

            var updated = new Dictionary<string, AgentPreferences>(agents, StringComparer.Ordinal);
            if (next.IsEmpty) updated.Remove(agentId);
            else updated[agentId] = next;
            Save(updated);
            agents = updated;
        }
    }

    private static Dictionary<string, AgentPreferences> Load(string path)
    {
        var result = new Dictionary<string, AgentPreferences>(StringComparer.Ordinal);
        try
        {
            using var input = File.OpenRead(path);
            var saved = JsonSerializer.Deserialize<Dictionary<string, AgentPreferences?>>(input);
            if (saved != null)
                foreach (var (agentId, state) in saved)
                {
                    if (string.IsNullOrWhiteSpace(agentId) || state == null) continue;
                    var pins = Normalize(state.Pins).ToArray();
                    var recents = Normalize(state.Recents).Take(RecentLimit).ToArray();
                    // Legacy Collapsed entries match the folded default, so only Expanded is kept.
                    var expanded = (state.Expanded ?? []).Where(p => p != null).Distinct(StringComparer.Ordinal)
                        .TakeLast(ExpandedLimit).ToArray();
                    var loaded = new AgentPreferences(pins, recents, expanded.Length == 0 ? null : expanded);
                    if (!loaded.IsEmpty) result.Add(agentId, loaded);
                }
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (JsonException) { } // Corrupt optional preferences shouldn't prevent opening chats.
        return result;
    }

    private static IEnumerable<string> Normalize(string[]? ids) =>
        (ids ?? []).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal);

    private void Save(Dictionary<string, AgentPreferences> updated)
    {
        var directory = Path.GetDirectoryName(path)!;
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        // A sibling temporary file ensures replacement is a same-filesystem rename.
        var temporary = Path.Combine(directory, $".chat-navigation-{Guid.NewGuid():N}.tmp");
        var output = CreatePrivateFile(temporary);
        try
        {
            using (output)
            {
                JsonSerializer.Serialize(output, updated);
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    private static FileStream CreatePrivateFile(string path)
    {
        if (!OperatingSystem.IsWindows())
            return new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            });

        using var identity = WindowsIdentity.GetCurrent();
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None,
            bufferSize: 4096, FileOptions.None, security);
    }

    // Expanded is optional so files written before project folds still load. A legacy
    // Collapsed list is read for compatibility but dropped: folders now start folded.
    // Null when empty, so files without unfolds keep the original Pins/Recents shape.
    private sealed record AgentPreferences(string[] Pins, string[] Recents,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        string[]? Expanded = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        string[]? Collapsed = null)
    {
        [System.Text.Json.Serialization.JsonIgnore]
        public bool IsEmpty => Pins.Length == 0 && Recents.Length == 0 && (Expanded ?? []).Length == 0;
    }
}
