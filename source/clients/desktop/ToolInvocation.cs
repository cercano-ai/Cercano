using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Cercano.Desktop;

/// <summary>One-line summary of a recorded tool call's arguments. This line is always visible, unlike
/// the owner-only exact detail, so it is built from what is known to be safe rather than by masking
/// what looks secret: command words, actions and ids must match a fixed vocabulary or format, and
/// paths, branches and hosts are shown part by part with unusual or key-shaped parts masked. A command
/// is shown up to its first word that is not a known flag, or a path or ref where one belongs. Free
/// text (patterns, queries, messages, tasks), other arguments and unknown fields are never shown;
/// a trailing "…" says a command had more.</summary>
internal static partial class ToolInvocation
{
    internal const string Mask = "•••";
    private const string More = " …";

    // Each program with the subcommands that may follow it.
    private static readonly Dictionary<string, HashSet<string>> Programs = Vocabulary(
        "git: add am apply bisect blame branch checkout cherry-pick clean clone commit config describe diff fetch grep init log ls-files merge merge-base mv pull push rebase reflog remote reset restore rev-list rev-parse revert rm show stash status switch tag worktree",
        "go: build clean doc env fmt generate get install list mod run test tool version vet work",
        "dotnet: add build clean format list new nuget pack publish restore run test tool",
        "cargo: add bench build check clean clippy doc fmt install run test update",
        "npm: audit ci install run start test", "pnpm: add build install run test", "yarn: add build install run test",
        "docker: build compose exec images inspect login logs ps pull push run stop",
        "kubectl: apply create delete describe exec get logs rollout",
        "gh: api auth issue pr release repo run workflow",
        "brew: info install list update upgrade", "pip: freeze install list show", "pip3: freeze install list show",
        "make: build clean install lint test", "swift: build package run test", "terraform: apply fmt init plan validate",
        "awk", "basename", "bash", "cat", "cd", "chmod", "chown", "cmake", "cp", "curl", "cut", "date", "df", "diff",
        "dirname", "du", "echo", "env", "export", "file", "find", "gofmt", "golangci-lint", "grep", "head", "java", "jq",
        "kill", "ln", "ls", "mkdir", "mv", "mysql", "node", "npx", "openssl", "perl", "pgrep", "pkill", "printf", "protoc",
        "ps", "psql", "pwd", "pytest", "python", "python3", "rg", "rm", "rsync", "ruby", "rustc", "scp", "sed", "sh",
        "sleep", "sort", "sqlite3", "ssh", "sshpass", "stat", "sudo", "tail", "tar", "tee", "test", "timeout", "touch", "tr",
        "tree", "uniq", "unzip", "wc", "wget", "which", "xargs", "xcodebuild", "zip", "zsh");

    private static readonly HashSet<string> StashActions =
        new(StringComparer.Ordinal) { "apply", "clear", "drop", "list", "pop", "push", "save", "show" };

    private static Dictionary<string, HashSet<string>> Vocabulary(params string[] entries) => entries
        .Select(entry => entry.Split(':', 2)).ToDictionary(parts => parts[0], parts => parts.Length == 1 ? [] :
            parts[1].Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);

    [GeneratedRegex(@"\A[\w.@+ -]{1,80}\z")]
    private static partial Regex PlainPart();

    // Issued key prefixes, or a long unbroken run mixing letters and digits.
    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:(?:sk|pk|rk)[-_]|gh[a-z]_|github_pat_|glpat-|xox[a-z]-|AKIA|ASIA|AIza|eyJ)[\w-]{6,}|(?=[A-Za-z]*[0-9])(?=[0-9]*[A-Za-z])[A-Za-z0-9]{20,}")]
    private static partial Regex KeyShape();

    [GeneratedRegex(@"\A(?:\*\*/)?\*\.[a-z]{1,6}\z")]
    private static partial Regex ExtensionGlob();

    [GeneratedRegex(@"\A(?:task|suite)_[0-9a-f]{32}\z")]
    private static partial Regex TaskId();

    [GeneratedRegex(@"\A[0-9]{1,7}\z")]
    private static partial Regex IssueNumber();

    [GeneratedRegex(@"\A[A-Za-z_]\w*=[^'""`$\\]*\z")]
    private static partial Regex Assignment();

    [GeneratedRegex(@"\A\s*[A-Za-z][A-Za-z0-9+.-]*:/|://")]
    private static partial Regex HasUrl();

    [GeneratedRegex(@"\A-[a-z]*c\z")]
    private static partial Regex ScriptFlag();

    internal static bool LooksLikeKey(string text) => KeyShape().IsMatch(text);

    /// <summary>Null when the arguments hold nothing that may be shown.</summary>
    internal static string? Summarize(string tool, string? args, string workDir = "")
    {
        if (string.IsNullOrEmpty(args) || Read(args) is not { } read) return null;
        var (fields, command, complete) = read;
        string Text(string key) => fields.GetValueOrDefault(key, "");
        string PathOf(string key) => Parts(Relative(Text(key), workDir));

        string? text;
        switch (tool)
        {
            case "Read" or "read_file" or "Write" or "write_file" or "Edit" or "edit_file" or "LS" or "list_dir" or
                "stat_file" or "rm_file" or "git_info" or "git_status" or "git_log" or "git_add" or "git_diff" or
                "git_diff_stat" or "git_squash" or "git_reset_hard" or "git_recover":
                text = PathOf("path") is { Length: > 0 } path ? path : PathOf("file_path");
                break;
            case "Glob" or "Grep" or "glob" or "grep" when Text("pattern").Length != 0:
                var glob = ExtensionGlob().IsMatch(Text("pattern")) ? Text("pattern") : "";
                text = PathOf("path") is { Length: > 0 } and not "." ? $"{glob} in {PathOf("path")}".TrimStart() : glob;
                break;
            case "plan_experiment":
                text = string.Join(" · ", new[] { PathOf("package"), Parts(Text("test")) }.Where(part => part.Length != 0));
                break;
            case "task_wait" or "task_list" or "task_inspect": text = TaskId().IsMatch(Text("task_id")) ? Text("task_id") : null; break;
            case "fetch" or "web_fetch": text = Site(Text("url")); break;
            case "git_stash": text = StashActions.Contains(Text("action")) ? Text("action") : null; break;
            case "git_bisect": text = PathOf("cwd"); break;
            case "git_land": text = Parts(Text("feature")); break;
            case "git_worktree": text = Parts(Text("branch")); break;
            case "git_push":
                text = $"{(Text("remote") is "origin" or "upstream" ? Text("remote") : "")} {Parts(Text("branch"))}".Trim();
                break;
            case "github_issue_close": text = IssueNumber().IsMatch(Text("number")) ? "#" + Text("number") : null; break;
            // Only tools that run commands: any other tool's fields have unknown meaning.
            case "Bash" or "bash" or "RunCommand" or "run_command" or "Terminal" or "terminal" or "shell":
                text = command.Count != 0 ? Command(command, workDir)
                    : Script(Text("cmd").Length != 0 ? Text("cmd") : Text("command"), workDir);
                if (text != null && !complete && !text.EndsWith(More, StringComparison.Ordinal)) text += More;
                break;
            default: text = null; break;
        }
        return string.IsNullOrEmpty(text) ? null : text;
    }

    // Program, subcommand, then known flags and checked operands up to the first other word.
    private static string? Command(IReadOnlyList<string> words, string workDir)
    {
        var name = words[0][(words[0].LastIndexOf('/') + 1)..];
        if (!Programs.TryGetValue(name, out var subcommands)) return null;
        if (name is "bash" or "sh" or "zsh" && words.Count > 2 && ScriptFlag().IsMatch(words[1]))
            return Script(words[2], workDir) is { } script ? $"{name}: {script}" : name + More;
        var text = name;
        var next = 1;
        if (next < words.Count && subcommands.Contains(words[next])) text += " " + words[next++];
        var (shown, _) = Arguments(name, words, next, workDir);
        foreach (var word in shown) text += " " + (word.Contains(' ') ? $"'{word}'" : word);
        return next + shown.Count < words.Count ? text + More : text;
    }

    // The first command of a script after any leading "cd" and variable assignments.
    private static string? Script(string script, string workDir)
    {
        var rest = script;
        while (true)
        {
            var end = rest.AsSpan().IndexOfAny("&|;\n");
            var words = (end < 0 ? rest : rest[..end]).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var tail = end < 0 ? "" : rest[end..].TrimStart('&', '|', ';', '\n', ' ');
            if (tail.Length != 0 && (words.Length == 0 || words[0] == "cd")) { rest = tail; continue; }
            var skipped = words.TakeWhile(word => Assignment().IsMatch(word)).Count();
            if (skipped == words.Length || Command(words[skipped..], workDir) is not { } text) return null;
            return (tail.Length != 0 || rest.Length != script.Length || skipped != 0) && !text.EndsWith(More, StringComparison.Ordinal)
                ? text + More : text;
        }
    }

    // A URL here is withheld whole: a credential can precede its "@".
    private static string Parts(string path) => HasUrl().IsMatch(path) ? Mask : string.Join('/', path.Split('/').Select(part =>
        part.Length == 0 || part == "~" || PlainPart().IsMatch(part) && !LooksLikeKey(part) ? part : Mask));

    // Scheme and host. An "@" anywhere can move credentials into what parses as the host.
    private static string? Site(string url)
    {
        if (url.Contains('@') || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            !uri.Host.Contains('.') && uri.Host != "localhost") return null;
        // Checked as written: parsing lowercases the host, which hides case-sensitive key prefixes.
        var at = url.IndexOf(uri.Host, url.IndexOf(':') + 1, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return null;
        var host = url.Substring(at, uri.Host.Length).Split('.').Select(part => Parts(part).ToLowerInvariant());
        return $"{uri.Scheme}://{string.Join('.', host)}{(uri.PathAndQuery.Length > 1 ? "/…" : "")}";
    }

    private static string Relative(string path, string workDir)
    {
        workDir = workDir.TrimEnd('/');
        if (!path.StartsWith('/')) return path;
        if (workDir.Length != 0)
        {
            if (path == workDir) return ".";
            if (path.StartsWith(workDir + "/", StringComparison.Ordinal)) return path[(workDir.Length + 1)..];
        }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return home.Length != 0 && path.StartsWith(home + "/", StringComparison.Ordinal) ? "~" + path[home.Length..] : path;
    }

    // Top-level scalars plus the cmd argv. Saved child turns cap arguments at 4 KB, so a cut
    // object still yields the complete values that precede the cut.
    private static (Dictionary<string, string> Fields, List<string> Command, bool Complete)? Read(string args)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var command = new List<string>();
        var complete = false;
        try
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(args), isFinalBlock: false, state: default);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return null;
            var key = "";
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject && reader.CurrentDepth == 0) { complete = true; break; }
                if (reader.TokenType == JsonTokenType.String && reader.CurrentDepth == 2 && key == "cmd")
                    command.Add(reader.GetString()!);
                if (reader.CurrentDepth != 1) continue;
                switch (reader.TokenType)
                {
                    case JsonTokenType.PropertyName: key = reader.GetString()!; break;
                    case JsonTokenType.String: fields[key] = reader.GetString()!; break;
                    case JsonTokenType.Number: fields[key] = Encoding.UTF8.GetString(reader.ValueSpan); break;
                    case JsonTokenType.True: fields[key] = "true"; break;
                    case JsonTokenType.False: fields[key] = "false"; break;
                }
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException) { }
        return (fields, command, complete);
    }
}
