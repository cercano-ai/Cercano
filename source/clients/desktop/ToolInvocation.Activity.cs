using System.Text.RegularExpressions;

namespace Cercano.Desktop;

/// <summary>What a recognised call does, in words, as the terminal says it (cli run_activity.go).
/// An unrecognised command is never paraphrased. Any path or ref named here passed the same checks
/// as the command line, and a search pattern is never shown.</summary>
internal static partial class ToolInvocation
{
    // Fixed words, so they can never carry a value of their own.
    private static readonly HashSet<string> Flags = new((
        "-- -a -al -b -f -h -l -la -lah -lh -ltr -n -p -r -race -rf -rn -s -sb -short -u -v " +
        "--abbrev-ref --all --cached --count --decorate --graph --is-ancestor --left-right --name-only --name-status " +
        "--no-build --no-color --no-merges --no-pager --no-restore --numstat --oneline --porcelain --quiet --short " +
        "--show-current --show-toplevel --staged --stat --verify").Split(' '), StringComparer.Ordinal);

    // Commands whose operands are paths, and git subcommands whose operands are paths or refs.
    private static readonly HashSet<string> TakesPaths =
        new("cat file head ls mkdir rm stat tail touch tree wc".Split(' '), StringComparer.Ordinal);
    private static readonly HashSet<string> TakesRefs =
        new("add blame diff log ls-files merge-base rev-list rev-parse show status".Split(' '), StringComparer.Ordinal);

    [GeneratedRegex(@"\A(?:-n?[0-9]{1,6}|-count=[0-9]{1,4})\z")]
    private static partial Regex CountFlag();

    [GeneratedRegex(@"\A[0-9]{1,6}\z")]
    private static partial Regex Count();

    /// <summary>Sets a sub-agent call's own line, its line inside a group, and its group's phrase.</summary>
    internal static void Apply(TranscriptRow row, string tool, string? args, string workDir = "")
    {
        row.Invocation = Summarize(tool, args, workDir);
        (row.Activity, row.ActivityGroup) = Activity(tool, args, workDir);
    }

    internal static (string? Call, string? Group) Activity(string tool, string? args, string workDir = "")
    {
        switch (tool.ToLowerInvariant())
        {
            case "read" or "read_file": return (null, "Reading files");
            case "edit" or "edit_file" or "write" or "write_file": return (null, "Editing files");
            case "grep" or "glob": return (null, "Searching files");
            case "ls" or "list_dir": return (null, "Listing directories");
            case "plan_experiment": return (null, "Running Go tests");
            case "dispatch" or "workflow": return (null, "Delegating work");
            case "task_wait" or "task_list" or "task_inspect": return (null, "Waiting on delegated tasks");
            case "bash" or "runcommand" or "run_command" or "terminal" or "shell": break;
            default: return default;
        }
        // Arguments cut short may be missing the part that says what the command does.
        if (string.IsNullOrEmpty(args) || Read(args) is not { Complete: true } read) return default;
        IReadOnlyList<string> words = read.Command;
        if (words.Count == 0)
        {
            var script = read.Fields.GetValueOrDefault("cmd") is { Length: > 0 } cmd ? cmd : read.Fields.GetValueOrDefault("command", "");
            if (script.AsSpan().IndexOfAny("&|;\n<>`$'\"\\(") >= 0) return default; // more than one plain command
            words = script.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        }
        return words.Count == 0 ? default : Activity(words, workDir);
    }

    private static (string? Call, string? Group) Activity(IReadOnlyList<string> words, string workDir)
    {
        var name = words[0];
        var action = words.Count > 1 ? words[1] : "";
        var operands = Arguments(name, words, name == "git" ? 2 : 1, workDir).Operands;
        string Named(string verb, string otherwise) => operands.Count != 0 ? $"{verb} {operands[0]}" : otherwise;
        switch (name)
        {
            case "git":
                const string state = "Checking Git branch state and history";
                var other = operands.Find(operand => !operand.Equals("HEAD", StringComparison.OrdinalIgnoreCase));
                return action switch
                {
                    "status" => ("Checking worktree cleanliness", state),
                    "rev-parse" => (operands.Count >= 2 && other != null ? "Comparing branch pointers with " + other
                        : words.Count(word => !word.StartsWith('-')) == 3 && operands is ["HEAD"] ? "Checking current commit" : null, state),
                    "rev-list" => (Divergent(operands), state),
                    "merge-base" => ("Finding common ancestor" + (other == null ? "" : " with " + other), state),
                    "log" => ("Reviewing recent commit history", state),
                    "diff" => ("Reviewing uncommitted changes", state),
                    "add" => ("Staging changes", "Editing files"),
                    _ => default
                };
            case "go": return action == "test" ? ("Running Go tests", "Running Go tests") : default;
            case "grep" or "rg" or "find": return ("Searching files", "Searching files");
            case "cat" or "head" or "tail": return (Named("Reading", "Reading files"), "Reading files");
            case "ls": return (Named("Listing", "Listing directory contents"), "Listing directories");
            case "sleep" or "wait": return ("Waiting", "Waiting");
            default: return default;
        }
    }

    private static string? Divergent(List<string> operands)
    {
        if (operands.Find(operand => operand.IndexOf("...", StringComparison.Ordinal) > 0) is not { } range) return null;
        var sides = range.Split("...", 2);
        return sides[0].Equals("HEAD", StringComparison.OrdinalIgnoreCase) ? "Listing divergent commits from " + sides[1]
            : $"Listing divergent commits between {sides[0]} and {sides[1]}";
    }

    // The words that may be shown, from the given one up to the first that may not, and which of
    // them are operands. Stopping there means an unknown flag's value is never taken for an operand.
    private static (List<string> Shown, List<string> Operands) Arguments(string name, IReadOnlyList<string> words, int next, string workDir)
    {
        var shown = new List<string>();
        var operands = new List<string>();
        var refs = name == "git" && words.Count > 1 && TakesRefs.Contains(words[1]);
        for (; next < words.Count; next++)
        {
            var word = words[next];
            if (Flags.Contains(word) || CountFlag().IsMatch(word) ||
                Count().IsMatch(word) && (name == "sleep" || words[next - 1] == "-n"))
            {
                shown.Add(word);
                continue;
            }
            if (word.Length == 0 || word[0] == '-' ||
                !(refs || TakesPaths.Contains(name) || name == "go" && word.StartsWith("./", StringComparison.Ordinal))) break;
            var plain = refs ? word.Replace("~", "").Replace("^", "") : word; // HEAD~2, main^
            var operand = plain.Length != 0 && plain != word && Parts(plain) == plain ? word : Parts(Relative(word, workDir));
            if (operand.Length == 0 || operand == Mask) break;
            shown.Add(operand);
            operands.Add(operand);
        }
        return (shown, operands);
    }
}
