package ui

import (
	"encoding/json"
	"strings"
	"testing"
	"time"

	"cercano/source/clients/cli/internal/render"
	"cercano/source/clients/cli/internal/theme"
)

// screenshotRunCommands returns the argv arrays from the screenshot case: a
// worktree-first branch-state sweep the main agent ran before landing work —
// 44 RunCommand calls cycling through these five git probes.
func screenshotRunCommands() [][]string {
	return [][]string{
		{"git", "status", "--porcelain"},
		{"git", "rev-parse", "HEAD", "main"},
		{"git", "rev-list", "--left-right", "HEAD...main"},
		{"git", "merge-base", "main", "HEAD"},
		{"git", "log", "--oneline"},
	}
}

// TestScreenshot_CollapsedRunGroupActivity is a rendered regression test for
// the screenshot case: 44 RunCommand calls with git cmd arrays must collapse
// into a concise activity description ("Checking Git branch state and
// history"), not a bare "44 Run" noun count. t.Logf captures the actual
// rendered output before/after so the fix is verified against reality, not
// expectation.
func TestScreenshot_CollapsedRunGroupActivity(t *testing.T) {
	styles := theme.NewStyles(theme.Cracker())
	md := render.NewMarkdown(theme.MarkdownStyle(theme.Cracker()))
	cmds := screenshotRunCommands()
	var entries []ToolEntry
	for i := 0; i < 44; i++ {
		cmd := cmds[i%len(cmds)]
		raw, _ := json.Marshal(map[string]any{"cmd": cmd})
		entries = append(entries, ToolEntry{
			ToolName:    "RunCommand",
			ArgsSummary: humanizeArgs("RunCommand", string(raw), "", ""),
			Status:      ToolStatusComplete,
			Duration:    time.Duration(20+i) * time.Millisecond,
			Folded:      true,
		})
	}
	out := stripAnsiCSI(renderToolGroup(entries, 100, styles, md, defaultOpts()))
	t.Logf("collapsed group render (44 RunCommand git probes):\n%s", out)
	t.Logf("SUMMARY LINE: %q", strings.Split(out, "\n")[0])
	if !strings.Contains(out, "Checking Git branch state and history") {
		t.Errorf("collapsed summary must describe the git branch-state activity, got: %q", out)
	}
	if strings.Contains(out, "44 Run") || strings.Contains(out, "44 RunCommand") {
		t.Errorf("collapsed summary must not be a bare tool-noun count, got: %q", strings.Split(out, "\n")[0])
	}
}

// Expanding the group must show individual readable per-call descriptions
// ("Finding common ancestor with main"), not raw argv walls — while detail
// expansion (the per-entry body) keeps the exact original args.
func TestScreenshot_ExpandedGroupPerCallDescriptions(t *testing.T) {
	styles := theme.NewStyles(theme.Cracker())
	md := render.NewMarkdown(theme.MarkdownStyle(theme.Cracker()))
	cmds := screenshotRunCommands()
	var entries []ToolEntry
	for i, cmd := range cmds {
		raw, _ := json.Marshal(map[string]any{"cmd": cmd})
		entries = append(entries, ToolEntry{
			ToolUseID:   "t" + string(rune('0'+i)),
			ToolName:    "RunCommand",
			ArgsSummary: humanizeArgs("RunCommand", string(raw), "", ""),
			FullArgs:    string(raw),
			Status:      ToolStatusComplete,
			Duration:    20 * time.Millisecond,
			Folded:      true,
		})
	}
	out := stripAnsiCSI(renderToolGroup(entries, 100, styles, md, groupRenderOpts{Expanded: true, FocusedIdx: -1}))
	t.Logf("expanded group render:\n%s", out)
	for _, want := range []string{
		"Checking worktree cleanliness",
		"Comparing branch pointers with main",
		"Listing divergent commits from main",
		"Finding common ancestor with main",
		"Reviewing recent commit history",
	} {
		if !strings.Contains(out, want) {
			t.Errorf("expanded group must show readable per-call description %q, got:\n%s", want, out)
		}
	}
}

// The collapsed group breakdown must show deterministic human activity nouns
// for the recurring families (file/search/git/test/delegation/wait), and fall
// back to the raw tool name for unknown or MCP-supplied tools.
func TestGroupBreakdownName_ActivityFamilies(t *testing.T) {
	cases := map[string]string{
		// file
		"read": "Read", "read_file": "Read",
		"write": "Write", "write_file": "Write",
		"edit": "Edit", "edit_file": "Edit",
		"stat_file": "Stat", "rm_file": "Delete",
		// search
		"grep": "Grep", "glob": "Glob",
		// shell
		"bash": "Bash", "run_command": "Run",
		// dir
		"ls": "LS", "list_dir": "LS",
		// git
		"git_add": "Git", "git_push": "Git", "git_land": "Git",
		// test
		"plan_experiment": "Test",
		// delegation
		"dispatch": "Delegate", "workflow": "Delegate",
		// wait
		"task_wait": "Wait", "task_list": "Wait", "task_inspect": "Wait",
		// budget / web
		"budget_request": "Budget",
		"fetch":          "Fetch", "web_fetch": "Fetch",
		"research": "Research", "deep_research": "Research",
	}
	for raw, want := range cases {
		if got := groupBreakdownName(raw); got != want {
			t.Errorf("groupBreakdownName(%q) = %q, want %q", raw, got, want)
		}
	}
	for _, raw := range []string{"mcp__vendor__new_tool", "future_tool"} {
		if got := groupBreakdownName(raw); got != raw {
			t.Errorf("groupBreakdownName(%q) = %q, want raw name passthrough", raw, got)
		}
	}
}

// In-progress rows use deterministic present-participle verbs for the same
// families; unknown tools keep their raw name (safe fallback).
func TestVerbForInProgress_ActivityFamilies(t *testing.T) {
	cases := map[string]string{
		"read_file":          "Reading",
		"write_file":         "Writing",
		"edit_file":          "Editing",
		"list_dir":           "Listing",
		"run_command":        "Running",
		"plan_experiment":    "Testing",
		"dispatch":           "Delegating",
		"workflow":           "Delegating",
		"task_wait":          "Waiting",
		"budget_request":     "Requesting budget",
		"fetch":              "Fetching",
		"deep_research":      "Researching",
		"git_bisect":         "Git",
		"github_issue_close": "Git",
	}
	for raw, want := range cases {
		if got := verbForInProgress(raw); got != want {
			t.Errorf("verbForInProgress(%q) = %q, want %q", raw, got, want)
		}
	}
	if got := verbForInProgress("mcp__vendor__new_tool"); got != "mcp__vendor__new_tool" {
		t.Errorf("verbForInProgress(unknown) = %q, want raw name", got)
	}
}

// Args summaries are deterministic one-liners per family; unknown tools fall
// back to sorted key=value scalar pairs of the raw call JSON.
func TestHumanizeArgs_ActivityFamilies(t *testing.T) {
	root, home := "/repo", "/home/u"
	cases := []struct {
		tool, args, want string
	}{
		{"read_file", `{"path":"/repo/a.go"}`, "a.go"},
		{"write_file", `{"path":"/repo/b.go","content":"x"}`, "b.go"},
		{"edit_file", `{"path":"/repo/c.go","old_string":"a","new_string":"b"}`, "c.go"},
		{"list_dir", `{"path":"/repo/d"}`, "d"},
		{"glob", `{"pattern":"*_test.go","path":"/repo/e"}`, "*_test.go in e"},
		{"grep", `{"pattern":"foo","path":"/repo/f"}`, "foo in f"},
		{"plan_experiment", `{"package":"./pkg","test":"TestFoo"}`, "./pkg · TestFoo"},
		{"plan_experiment", `{"test":"TestFoo"}`, "TestFoo"},
		{"dispatch", `{"task":"fix the  bug\nacross lines","class":"feature"}`, "fix the bug across lines"},
		{"workflow", `{"task":"ship it"}`, "ship it"},
		{"task_wait", `{"task_id":"t-1"}`, "t-1"},
		{"task_list", `{"task_id":"t-2"}`, "t-2"},
		{"budget_request", `{"reason":"almost   done","progress":"p"}`, "almost done"},
		{"fetch", `{"url":"https://example.com"}`, "https://example.com"},
		{"research", `{"query":"how do   tools render"}`, "how do tools render"},
		{"git_stash", `{"action":"push"}`, "push"},
		{"git_bisect", `{"good":"a1b2","bad":"c3d4"}`, "a1b2..c3d4"},
		{"git_land", `{"feature":"feat-x"}`, "feat-x"},
		{"git_worktree", `{"branch":"br"}`, "br"},
		{"git_diff", `{"path":"/repo/g.go"}`, "g.go"},
	}
	for _, tc := range cases {
		got := humanizeArgs(tc.tool, tc.args, root, home)
		if got != tc.want {
			t.Errorf("humanizeArgs(%q) = %q, want %q", tc.tool, got, tc.want)
		}
	}
	// Unknown tool: safe raw fallback — sorted scalar pairs, no guessing.
	got := humanizeArgs("mcp__vendor__new_tool", `{"zebra":1,"alpha":"x"}`, root, home)
	if got != "alpha=x zebra=1" {
		t.Errorf("humanizeArgs(unknown) = %q, want sorted scalar pairs", got)
	}
}

// The collapsed group summary must show how many calls failed ("— N failed")
// so failures stay visible without expanding the run.
func TestRenderGroupSummary_ShowsFailureCountWhenCollapsed(t *testing.T) {
	styles := theme.NewStyles(theme.Cracker())
	okRead := makeCompletedTool("read_file", 5*time.Millisecond)
	badGit := makeCompletedTool("git_diff", 7*time.Millisecond)
	badGit.Status = ToolStatusError
	okWait := makeCompletedTool("task_wait", 3*time.Millisecond)
	out := renderGroupSummary([]ToolEntry{okRead, badGit, okWait}, 100, styles, false, false)
	s := stripAnsiCSI(out)
	if !strings.Contains(s, "3 tool calls") {
		t.Errorf("expected summary to count 3 calls, got: %q", s)
	}
	if !strings.Contains(s, "Read, Git, Wait") {
		t.Errorf("expected humanized breakdown in first-seen order, got: %q", s)
	}
	if !strings.Contains(s, "— 1 failed") {
		t.Errorf("expected '— 1 failed' segment in collapsed summary, got: %q", s)
	}
	if !strings.Contains(s, "⚠") {
		t.Errorf("expected error glyph in collapsed summary, got: %q", s)
	}
}

// A fully successful collapsed group shows the success glyph and no failure
// segment.
func TestRenderGroupSummary_AllSuccessHasNoFailureSegment(t *testing.T) {
	styles := theme.NewStyles(theme.Cracker())
	entries := []ToolEntry{
		makeCompletedTool("read_file", 5*time.Millisecond),
		makeCompletedTool("edit_file", 6*time.Millisecond),
	}
	out := renderGroupSummary(entries, 100, styles, false, false)
	s := stripAnsiCSI(out)
	if strings.Contains(s, "failed") {
		t.Errorf("successful run must not mention failures, got: %q", s)
	}
	if !strings.Contains(s, "✓") {
		t.Errorf("expected success glyph, got: %q", s)
	}
}

// Detail expansion keeps the exact original args: unfolding a group member
// shows the raw command line in the header and the exact cmd array JSON in
// the body — the readable activity description is only a summary affordance,
// never a replacement for the real args.
func TestScreenshot_DetailExpansionShowsExactArgs(t *testing.T) {
	styles := theme.NewStyles(theme.Cracker())
	md := render.NewMarkdown(theme.MarkdownStyle(theme.Cracker()))
	raw, _ := json.Marshal(map[string]any{"cmd": []string{"git", "rev-parse", "HEAD", "main"}})
	entries := []ToolEntry{
		{ToolUseID: "t1", ToolName: "RunCommand", ArgsSummary: humanizeArgs("RunCommand", string(raw), "", ""), FullArgs: string(raw), Status: ToolStatusComplete, Duration: 20 * time.Millisecond, Folded: true},
		{ToolUseID: "t2", ToolName: "RunCommand", ArgsSummary: humanizeArgs("RunCommand", string(raw), "", ""), FullArgs: string(raw), Status: ToolStatusComplete, Duration: 20 * time.Millisecond, Folded: true},
	}
	// Unfold the first member's detail (entry body), keep the group expanded.
	entries[0].Folded = false
	out := stripAnsiCSI(renderToolGroup(entries, 120, styles, md, groupRenderOpts{Expanded: true, FocusedIdx: -1}))
	t.Logf("detail-expanded group render:\n%s", out)
	if !strings.Contains(out, "git rev-parse HEAD main") {
		t.Errorf("detail expansion must show the exact original command line, got:\n%s", out)
	}
	if !strings.Contains(out, `"cmd":["git","rev-parse","HEAD","main"]`) {
		t.Errorf("detail expansion must show the exact original cmd array JSON, got:\n%s", out)
	}
}
