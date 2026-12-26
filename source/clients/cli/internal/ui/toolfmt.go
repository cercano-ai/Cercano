// Package ui — humanized formatting for tool-call scrollback lines.
//
// The agent stream hands the CLI two raw strings per tool call: the verbatim
// tool-call JSON (args) and a server-built one-line summary (result). Dumping
// those directly reads like machine output — `Bash {"cmd":[...]}  ✓ # Cercano`.
// These helpers turn them into a glanceable line: the meaningful argument as
// plain text, and a result blurb of "<detail> · <timing>".
//
// Everything here is CLI-side and pure (no engine/proto changes). Timing is
// measured by the caller (wall clock between exec-start and exec-complete) and
// passed in, because the wire carries no duration. Result detail is limited to
// what the server summary already exposes: tool summaries that are actually
// file/path content (Read, Glob, Grep) are suppressed to timing-only, since
// the CLI can't mine counts the engine never sent.
package ui

import (
	"encoding/json"
	"fmt"
	"sort"
	"strings"
	"time"
)

// verbForInProgress maps a tool name to its active-voice present-participle
// form ("Read" → "Reading"). Used for the in-progress display so the line
// reads like a live status ("Reading internal/foo.go …") rather than a noun
// phrase. Falls back to the original name when no special form is mapped —
// safer than guessing for tools we don't recognise.
func verbForInProgress(tool string) string {
	switch strings.ToLower(tool) {
	case "read", "read_file":
		return "Reading"
	case "write", "write_file":
		return "Writing"
	case "edit", "edit_file":
		return "Editing"
	case "bash":
		return "Running"
	case "run_command":
		return "Running"
	case "grep":
		return "Searching"
	case "glob":
		return "Matching"
	case "ls", "list_dir":
		return "Listing"
	case "stat_file":
		return "Stating"
	case "rm_file":
		return "Deleting"
	case "plan_experiment":
		return "Testing"
	case "dispatch", "workflow":
		return "Delegating"
	case "task_wait", "task_list", "task_inspect":
		return "Waiting"
	case "budget_request":
		return "Requesting budget"
	case "fetch", "web_fetch":
		return "Fetching"
	case "research", "web_research", "deep_research":
		return "Researching"
	}
	if strings.HasPrefix(strings.ToLower(tool), "git_") || tool == "github_issue_close" {
		return "Git"
	}
	return tool
}

// formatDur renders a duration for the result blurb: "686ms", "1.23s", or
// "<1ms" for anything that rounds below a millisecond (sub-ms timings are noise,
// not signal, and "0s" reads as broken).
func formatDur(d time.Duration) string {
	if d < time.Millisecond {
		return "<1ms"
	}
	return d.Round(time.Millisecond).String()
}

// relPath makes an absolute path readable: relative to the project root when it
// lives under it, "~/…" when under the home dir, otherwise unchanged. Paths that
// are already relative pass through untouched.
func relPath(p, root, home string) string {
	if !strings.HasPrefix(p, "/") {
		return p
	}
	if p == root {
		return "."
	}
	if root != "" && strings.HasPrefix(p, root+"/") {
		return p[len(root)+1:]
	}
	if home != "" && strings.HasPrefix(p, home+"/") {
		return "~/" + p[len(home)+1:]
	}
	return p
}

// humanizeArgs turns a tool's raw call JSON into a one-line argument summary.
// Unknown tools fall back to sorted "key=value" pairs of their scalar args.
func humanizeArgs(tool, argsJSON, root, home string) string {
	if isSessionControlTool(tool) {
		return ""
	}
	var m map[string]any
	if err := json.Unmarshal([]byte(argsJSON), &m); err != nil {
		return strings.Join(strings.Fields(argsJSON), " ")
	}

	str := func(k string) string {
		if v, ok := m[k].(string); ok {
			return v
		}
		return ""
	}

	switch tool {
	case "Bash", "RunCommand", "run_command":
		return shellJoin(toStrings(m["cmd"]))
	case "Read", "read_file", "Write", "write_file", "Edit", "edit_file", "LS", "list_dir", "stat_file", "rm_file":
		return relPath(str("path"), root, home)
	case "Glob", "Grep", "glob", "grep":
		pat := str("pattern")
		if p := str("path"); p != "" {
			if rp := relPath(p, root, home); rp != "" && rp != "." {
				return pat + " in " + rp
			}
		}
		return pat
	case "plan_experiment":
		if t := str("test"); t != "" {
			if p := str("package"); p != "" {
				return p + " · " + t
			}
			return t
		}
		return str("package")
	case "dispatch", "workflow":
		// Delegation: the child's task text, flattened to one line.
		return truncate(strings.Join(strings.Fields(str("task")), " "), 60)
	case "task_wait", "task_list", "task_inspect":
		return str("task_id")
	case "budget_request":
		// budget_request grants nothing; show what was asked for.
		return truncate(strings.Join(strings.Fields(str("reason")), " "), 60)
	case "fetch", "web_fetch":
		return str("url")
	case "research", "web_research", "deep_research":
		return truncate(strings.Join(strings.Fields(str("query")), " "), 60)
	case "git_commit":
		return str("message")
	case "git_info", "git_status", "git_log", "git_add", "git_diff", "git_diff_stat", "git_squash", "git_reset_hard", "git_recover":
		return relPath(str("path"), root, home)
	case "git_stash":
		return str("action")
	case "git_bisect":
		if g, b := str("good"), str("bad"); g != "" && b != "" {
			return g + ".." + b
		}
		return relPath(str("cwd"), root, home)
	case "git_land":
		return str("feature")
	case "git_worktree":
		return str("branch")
	case "git_push":
		rb := strings.TrimSpace(str("remote") + " " + str("branch"))
		return rb
	case "github_issue_close":
		if n, ok := m["number"].(float64); ok && n > 0 {
			return fmt.Sprintf("#%.0f", n)
		}
	}
	return scalarPairs(m)
}

// humanizeResult composes the result blurb shown after the status glyph as
// "<detail> · <timing>", or just "<timing>" when there's no detail. The detail
// is the server's structured, content-free outcome token (ToolExecComplete.
// detail); on error the (trimmed) error summary takes its place.
func humanizeResult(detail, errSummary string, isErr bool, d time.Duration) string {
	out := strings.TrimSpace(detail)
	if isErr {
		out = truncate(strings.TrimSpace(errSummary), 60)
	}
	timing := formatDur(d)
	if out == "" {
		return timing
	}
	return out + " · " + timing
}

// shellJoin renders an argv slice as a copy-pasteable command line, single-
// quoting only tokens that contain whitespace or are empty.
func shellJoin(argv []string) string {
	out := make([]string, len(argv))
	for i, a := range argv {
		if a == "" || strings.ContainsAny(a, " \t\n") {
			out[i] = "'" + a + "'"
		} else {
			out[i] = a
		}
	}
	return strings.Join(out, " ")
}

// splitShellWords splits a single-line shell command into words, honoring
// single quotes, double quotes, and backslash escapes. It reports false when
// the string contains an unterminated quote. It is deliberately minimal: it
// exists to recognize — never to interpret — the narrow bash -c stash shapes
// shown on approval cards.
func splitShellWords(s string) ([]string, bool) {
	var words []string
	var cur strings.Builder
	inWord := false
	quote := byte(0)
	flush := func() {
		if inWord {
			words = append(words, cur.String())
			cur.Reset()
			inWord = false
		}
	}
	for i := 0; i < len(s); i++ {
		c := s[i]
		switch {
		case quote != 0:
			if c == quote {
				quote = 0
			} else {
				cur.WriteByte(c)
			}
		case c == '\'' || c == '"':
			quote = c
			inWord = true
		case c == '\\' && i+1 < len(s):
			i++
			cur.WriteByte(s[i])
			inWord = true
		case c == ' ' || c == '\t':
			flush()
		default:
			cur.WriteByte(c)
			inWord = true
		}
	}
	if quote != 0 {
		return nil, false
	}
	flush()
	return words, true
}

// toStrings coerces a decoded JSON array into a []string, dropping non-strings.
func toStrings(v any) []string {
	arr, ok := v.([]any)
	if !ok {
		return nil
	}
	out := make([]string, 0, len(arr))
	for _, e := range arr {
		if s, ok := e.(string); ok {
			out = append(out, s)
		}
	}
	return out
}

// scalarPairs renders an object's scalar fields as sorted "key=value" pairs.
// Stable order keeps the line deterministic across renders.
func scalarPairs(m map[string]any) string {
	keys := make([]string, 0, len(m))
	for k, v := range m {
		switch v.(type) {
		case string, float64, bool:
			keys = append(keys, k)
		}
	}
	sort.Strings(keys)
	parts := make([]string, 0, len(keys))
	for _, k := range keys {
		parts = append(parts, fmt.Sprintf("%s=%v", k, m[k]))
	}
	return strings.Join(parts, " ")
}

func truncate(s string, max int) string {
	r := []rune(s)
	if len(r) <= max {
		return s
	}
	return string(r[:max]) + "…"
}
