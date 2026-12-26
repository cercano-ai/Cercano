// Package ui — deterministic activity descriptions for the transcript.
//
// Tool rows and collapsed group summaries need stable, human-readable names
// for the recurring activity families: file operations, search, git, tests,
// delegation, and waiting on delegated tasks. activityLabel is the single
// source of that mapping — per-call rows, in-progress verbs, and group
// breakdowns all derive from it, so the same operation reads the same way in
// the main conversation, in autonomous and delegated task tabs, and in
// replayed transcripts.
//
// Unknown tools map to "" — callers fall back to the raw tool name so
// MCP-supplied and future tools surface intact instead of being mislabeled
// (safe raw fallback).
package ui

import "strings"

// activityLabel maps a raw tool name to its deterministic activity noun
// ("Read", "Git", "Delegate", "Wait"). Empty string means unknown.
func activityLabel(tool string) string {
	switch strings.ToLower(tool) {
	case "read", "read_file":
		return "Read"
	case "write", "write_file":
		return "Write"
	case "edit", "edit_file":
		return "Edit"
	case "bash":
		return "Bash"
	case "run_command":
		return "Run"
	case "grep":
		return "Grep"
	case "glob":
		return "Glob"
	case "ls", "list_dir":
		return "LS"
	case "stat_file":
		return "Stat"
	case "rm_file":
		return "Delete"
	case "fetch", "web_fetch":
		return "Fetch"
	case "research", "web_research", "deep_research":
		return "Research"
	case "plan_experiment":
		return "Test"
	case "dispatch", "workflow":
		return "Delegate"
	case "task_wait", "task_list", "task_inspect":
		return "Wait"
	case "budget_request":
		return "Budget"
	}
	if strings.HasPrefix(strings.ToLower(tool), "git_") {
		return "Git"
	}
	return ""
}
