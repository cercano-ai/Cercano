// Package ui — readable activity descriptions for shell commands.
//
// RunCommand/Bash calls carry argv arrays, not tool-shaped args, so their
// transcript rows would otherwise read as raw command walls ("RunCommand
// git rev-parse HEAD main") and collapsed runs of them as bare noun counts
// ("44 tool calls (44 Run)"). This file classifies well-known command
// families into concise human activities:
//
//	per call:  "Finding common ancestor with main"
//	collapsed: "Checking Git branch state and history"
//
// Recognition is deliberately narrow and failure-safe: a command we don't
// recognize maps to "" and every caller keeps the exact original command
// line — we never paraphrase an unknown script and never guess at its
// outcome (outcome color stays ✓/⚠/… from the result, as everywhere else).
package ui

import (
	"encoding/json"
	"strings"
)

// runActivityFamilies are the command shapes whose purpose we can state
// without guessing. Keys are family names; the per-call description comes
// from runCallDescription, the collapsed-group phrase from
// familyGroupPhrase.
const (
	famGitState  = "git-state"  // read-only branch/state probes
	famGoTest    = "go-test"    // Go test runs
	famSearch    = "search"     // file/content search
	famRead      = "read"       // reading file contents
	famList      = "list"       // directory listings
	famEditFiles = "edit-files" // writing/editing file contents
	famWait      = "wait"       // deliberate waiting
	famDelegate  = "delegate"   // delegating work to child tasks
	famPoll      = "poll"       // polling/waiting on delegated tasks
)

// isRunTool reports whether a tool name is the shell-execution family
// (argv-array cmd args).
func isRunTool(tool string) bool {
	switch strings.ToLower(tool) {
	case "bash", "run_command", "runcommand":
		return true
	}
	return false
}

// runCmdArgv extracts the argv array behind a run-family ToolEntry: the
// exact `cmd` array from FullArgs when recorded, otherwise a field split of
// the humanized command line. Returns nil when neither is available.
func runCmdArgv(e ToolEntry) []string {
	if isRunTool(e.ToolName) {
		var a struct {
			Cmd []string `json:"cmd"`
		}
		if e.FullArgs != "" && json.Unmarshal([]byte(e.FullArgs), &a) == nil && len(a.Cmd) > 0 {
			return a.Cmd
		}
		if e.ArgsSummary != "" {
			return strings.Fields(e.ArgsSummary)
		}
	}
	return nil
}

// runCallDescription maps an argv array to a concise readable description
// of what the call does. Empty string means unrecognized — callers keep the
// exact original command (safe fallback; never paraphrase unknown scripts).
func runCallDescription(cmd []string) string {
	if len(cmd) == 0 {
		return ""
	}
	prog, args := cmd[0], cmd[1:]
	nonFlags := nonFlagArgs(args)
	switch prog {
	case "git":
		if len(args) == 0 {
			return ""
		}
		switch args[0] {
		case "status":
			return "Checking worktree cleanliness"
		case "rev-parse":
			refs := nonFlagArgs(args[1:])
			if len(refs) >= 2 {
				// e.g. `git rev-parse HEAD main` — comparing HEAD against a ref.
				if other := otherThan(refs, "HEAD"); other != "" {
					return "Comparing branch pointers with " + other
				}
			}
			if len(refs) == 1 && refs[0] == "HEAD" {
				return "Checking current commit"
			}
			return ""
		case "rev-list":
			for _, a := range args[1:] {
				if i := strings.Index(a, "..."); i > 0 {
					right := a[i+3:]
					if strings.EqualFold(a[:i], "HEAD") {
						return "Listing divergent commits from " + right
					}
					return "Listing divergent commits between " + a[:i] + " and " + right
				}
			}
			return ""
		case "merge-base":
			if other := otherThan(nonFlagArgs(args[1:]), "HEAD"); other != "" {
				return "Finding common ancestor with " + other
			}
			return "Finding common ancestor"
		case "log":
			return "Reviewing recent commit history"
		case "diff":
			return "Reviewing uncommitted changes"
		case "add":
			return "Staging changes"
		}
		return ""
	case "go":
		if len(args) > 0 && args[0] == "test" {
			return "Running Go tests"
		}
		return ""
	case "grep", "rg":
		if len(nonFlags) > 0 {
			return "Searching files for “" + nonFlags[0] + "”"
		}
		return "Searching files"
	case "find":
		return "Searching files"
	case "cat", "head", "tail":
		if len(nonFlags) > 0 {
			return "Reading " + nonFlags[0]
		}
		return "Reading files"
	case "ls":
		if len(nonFlags) > 0 {
			return "Listing " + nonFlags[0]
		}
		return "Listing directory contents"
	case "sleep", "wait":
		return "Waiting"
	}
	return ""
}

// runCmdFamily maps an argv array to a coarse activity family (one of the
// fam* constants) for collapsed-group phrasing. Empty means unrecognized.
func runCmdFamily(cmd []string) string {
	if len(cmd) == 0 {
		return ""
	}
	prog, args := cmd[0], cmd[1:]
	switch prog {
	case "git":
		if len(args) > 0 {
			switch args[0] {
			case "status", "rev-parse", "rev-list", "merge-base", "log", "diff":
				return famGitState
			case "add":
				return famEditFiles
			}
		}
		return ""
	case "go":
		if len(args) > 0 && args[0] == "test" {
			return famGoTest
		}
		return ""
	case "grep", "rg", "find":
		return famSearch
	case "cat", "head", "tail":
		return famRead
	case "ls":
		return famList
	case "sleep", "wait":
		return famWait
	}
	return ""
}

// nonFlagArgs returns args that aren't -f/--flag options (best effort: the
// value side of -n2 style short flags is rare in the recognized shapes).
func nonFlagArgs(args []string) []string {
	out := make([]string, 0, len(args))
	for _, a := range args {
		if strings.HasPrefix(a, "-") {
			continue
		}
		out = append(out, a)
	}
	return out
}

// otherThan returns the first arg that isn't the named one ("HEAD"), for
// "compare against <ref>" phrasing.
func otherThan(args []string, name string) string {
	for _, a := range args {
		if !strings.EqualFold(a, name) {
			return a
		}
	}
	return ""
}

// toolActivityFamily maps a non-run tool name to a family for collapsed
// group phrasing. Empty means unrecognized.
func toolActivityFamily(tool string) string {
	switch strings.ToLower(tool) {
	case "read", "read_file":
		return famRead
	case "edit", "edit_file", "write", "write_file":
		return famEditFiles
	case "grep", "glob":
		return famSearch
	case "ls", "list_dir":
		return famList
	case "plan_experiment":
		return famGoTest
	case "dispatch", "workflow":
		return famDelegate
	case "task_wait", "task_list", "task_inspect":
		return famPoll
	}
	return ""
}

// familyGroupPhrase is the concise collapsed-run activity per family —
// an activity verb phrase, never a bare tool noun.
func familyGroupPhrase(fam string) string {
	switch fam {
	case famGitState:
		return "Checking Git branch state and history"
	case famGoTest:
		return "Running Go tests"
	case famSearch:
		return "Searching files"
	case famRead:
		return "Reading files"
	case famList:
		return "Listing directories"
	case famEditFiles:
		return "Editing files"
	case famWait:
		return "Waiting"
	case famDelegate:
		return "Delegating work"
	case famPoll:
		return "Waiting on delegated tasks"
	}
	return ""
}

// groupActivityPhrase derives a concise activity description for a whole
// collapsed run — but only when every member maps to the same family.
// Anything unrecognized or mixed keeps the numeric breakdown fallback,
// because a heterogeneous run has no single honest activity phrase.
func groupActivityPhrase(completed []ToolEntry) string {
	if len(completed) == 0 {
		return ""
	}
	fam := ""
	for _, e := range completed {
		var f string
		if argv := runCmdArgv(e); argv != nil {
			f = runCmdFamily(argv)
		} else {
			f = toolActivityFamily(e.ToolName)
		}
		if f == "" {
			return ""
		}
		if fam == "" {
			fam = f
		} else if f != fam {
			return ""
		}
	}
	return familyGroupPhrase(fam)
}
