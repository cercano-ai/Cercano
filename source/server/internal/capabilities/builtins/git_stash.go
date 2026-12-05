package builtins

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"os/exec"
	"regexp"
	"strings"

	"cercano/source/server/internal/capabilities"
)

// gitStashCap manages the stash stack without shell wrapping, so approval
// cards can always render a faithful command line.
type gitStashCap struct{}

// GitStash constructs the git_stash capability. X-tier: stash actions
// revert (push) or rewrite (pop/apply/drop) the working tree and are easy
// to forget, so the confirm gate must fire even in Permissive and Bypass
// modes — the prompt is the user-facing approval, as with suggest_plan.
func GitStash() capabilities.Capability { return gitStashCap{} }

func (gitStashCap) Name() string            { return "git_stash" }
func (gitStashCap) Tier() capabilities.Tier { return capabilities.TierX }
func (gitStashCap) Surfaces() capabilities.Surface {
	return capabilities.SurfaceAgent | capabilities.SurfaceMCP
}
func (gitStashCap) Description() string {
	return "Manage the git stash stack. Args: {action: push|pop|apply|list|drop, message?: string (push), paths?: [string] (push), include_untracked?: bool (push), index?: number or stash ref (pop/apply/drop), cwd?: string}."
}
func (gitStashCap) Schema() capabilities.Schema {
	return capabilities.Schema(`{
		"type": "object",
		"required": ["action"],
		"properties": {
			"action":            {"type": "string", "enum": ["push", "pop", "apply", "list", "drop"]},
			"message":           {"type": "string"},
			"paths":             {"type": "array", "items": {"type": "string"}},
			"include_untracked": {"type": "boolean"},
			"index":             {},
			"cwd":               {"type": "string"}
		}
	}`)
}

type gitStashArgs struct {
	Action           string          `json:"action"`
	Message          string          `json:"message"`
	Paths            []string        `json:"paths"`
	IncludeUntracked bool            `json:"include_untracked"`
	Index            json.RawMessage `json:"index"`
	Cwd              string          `json:"cwd"`
}

// stashRefPattern accepts only "5", "stash@{5}", and "stash@{0}^{tree}"-free
// plain refs. Anything else (especially flag-looking strings) is refused so a
// crafted index can never inject extra git flags.
var stashRefPattern = regexp.MustCompile(`^(stash@\{[0-9]+\}|[0-9]+)$`)

// stashIndexRef converts the decoded index argument into a single git argv
// element ("stash@{3}" form). An empty index means the default stash@{0}.
func stashIndexRef(raw json.RawMessage) (string, error) {
	if len(raw) == 0 || string(raw) == "null" {
		return "", nil
	}
	var n int
	if err := json.Unmarshal(raw, &n); err == nil {
		return fmt.Sprintf("stash@{%d}", n), nil
	}
	var s string
	if err := json.Unmarshal(raw, &s); err == nil {
		if !stashRefPattern.MatchString(s) {
			return "", fmt.Errorf("git_stash: index must be a number or stash@{N}, got %q", s)
		}
		if strings.HasPrefix(s, "stash@{") {
			return s, nil
		}
		return "stash@{" + s + "}", nil
	}
	return "", errors.New("git_stash: index must be a number or stash@{N}")
}

func (gitStashCap) Execute(ctx context.Context, call *capabilities.Call) (*capabilities.Result, error) {
	var a gitStashArgs
	if err := json.Unmarshal(call.Args, &a); err != nil {
		return nil, fmt.Errorf("git_stash: parse args: %w", err)
	}
	ref, err := stashIndexRef(a.Index)
	if err != nil {
		return nil, err
	}

	var args []string
	detail := ""
	switch a.Action {
	case "push":
		args = []string{"stash", "push"}
		if a.IncludeUntracked {
			args = append(args, "-u")
		}
		if a.Message != "" {
			args = append(args, "-m", a.Message)
		}
		if len(a.Paths) > 0 {
			args = append(args, "--")
			args = append(args, a.Paths...)
		}
		detail = "stash pushed"
	case "pop", "apply":
		args = []string{"stash", a.Action}
		if ref != "" {
			args = append(args, ref)
		}
		detail = "stash " + a.Action + "ed"
		if a.Action == "apply" {
			detail = "stash applied (kept)"
		}
	case "drop":
		args = []string{"stash", "drop"}
		if ref != "" {
			args = append(args, ref)
		}
		detail = "stash dropped"
	case "list":
		args = []string{"stash", "list"}
		detail = "stash list"
	default:
		return nil, fmt.Errorf("git_stash: action must be push, pop, apply, list, or drop (got %q)", a.Action)
	}

	cmd := exec.CommandContext(ctx, "git", args...)
	dir := a.Cwd
	if dir == "" {
		dir = call.WorkDir
	}
	if dir != "" {
		cmd.Dir = dir
	}
	out, err := cmd.CombinedOutput()
	if err != nil {
		return nil, fmt.Errorf("git_stash: %w: %s", err, string(bytes.TrimSpace(out)))
	}
	res := capabilities.NewTextResult(string(bytes.TrimSpace(out)))
	res.Detail = detail
	return res, nil
}
