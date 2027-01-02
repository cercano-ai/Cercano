package builtins

import (
	"context"
	"encoding/json"
	"fmt"
	"strings"

	"cercano/source/server/internal/capabilities"
)

type requestAutonomousExecutionCap struct{}

type requestAutonomousExecutionArgs struct {
	Effort       string   `json:"effort"`
	Summary      string   `json:"summary"`
	PlanPath     string   `json:"plan_path"`
	SpecPath     string   `json:"spec_path"`
	Reason       string   `json:"reason"`
	Goal         string   `json:"goal"`
	DoneWhen     []string `json:"done_when"`
	Constraints  []string `json:"constraints"`
	ReviewPoints []string `json:"review_points"`
	Destination  string   `json:"destination"`
}

// DestinationNewChat is the only named destination: the user explicitly asked
// to run the approved plan in a new chat. It is honored only by the host's
// new-chat route; it never falls back to running here.
const DestinationNewChat = "new_chat"

// RequestedExecutionDestination returns the destination a
// request_autonomous_execution call asked for, or "" for the ordinary choice
// (including unreadable args, which the capability itself rejects).
func RequestedExecutionDestination(args json.RawMessage) string {
	var a struct {
		Destination string `json:"destination"`
	}
	if json.Unmarshal(args, &a) != nil {
		return ""
	}
	return strings.TrimSpace(a.Destination)
}

// NewChatNotStartedAdvice closes every refusal of a requested new chat. A new
// chat request must never be quietly replaced by another way of executing.
const NewChatNotStartedAdvice = "Nothing is executing. Do not start the plan in this chat, and do not substitute dispatch or manual step-by-step execution for the requested new chat. Tell the user why, and ask how they want to proceed."

// RequestAutonomousExecution asks whether an approved plan should be executed
// hands-off under a concrete autonomous run brief. It is the single approval
// boundary for approved-plan autonomous entry: yes saves the autonomy ledger and
// enters autonomous mode; no means proceed step-by-step under executing-plans.
func RequestAutonomousExecution() capabilities.Capability { return requestAutonomousExecutionCap{} }

func (requestAutonomousExecutionCap) Name() string            { return "request_autonomous_execution" }
func (requestAutonomousExecutionCap) Tier() capabilities.Tier { return capabilities.TierX }
func (requestAutonomousExecutionCap) Surfaces() capabilities.Surface {
	return capabilities.SurfaceAgent
}
func (requestAutonomousExecutionCap) Description() string {
	return "After request_plan_approval succeeds, ask the user whether to execute the approved plan to completion autonomously under the supplied run brief. The user is shown a single y/n/d/c prompt containing the plan context and brief. On yes, the autonomy ledger is saved and autonomous mode starts; on no, continue step-by-step with human approval. Draft the brief to authorize routine in-scope implementation choices, edits, debugging, tests, validation, and local checkpoints without renewed approval, while preserving tool permission gates. Only when the user explicitly asks to run the plan in a new chat, pass destination: new_chat; the prompt then offers only the new chat, which starts in a new worktree at the approved commit (Git) or in the same project folder (no Git). If a new chat cannot be offered, or the user declines or answers with an in-place Allow, the request is refused and Nothing executes here; never substitute dispatch or manual execution for a requested new chat. Omit destination for the ordinary choice. plan_path and spec_path are relative to the project, not to the conversation folder."
}
func (requestAutonomousExecutionCap) Schema() capabilities.Schema {
	return capabilities.Schema(`{
		"type":"object",
		"properties":{
			"effort":{"type":"string","description":"Effort directory or slug, e.g. efforts/migrate-config-loader."},
			"summary":{"type":"string","description":"Concise summary of the approved plan."},
			"plan_path":{"type":"string","description":"Path to the approved plan.md, relative to the project (the approved project root), e.g. efforts/<slug>/plan.md."},
			"spec_path":{"type":"string","description":"Path to the approved spec.md, relative to the project (the approved project root), e.g. efforts/<slug>/spec.md."},
			"destination":{"type":"string","enum":["new_chat"],"description":"Optional. Set to new_chat only when the user explicitly asked to execute the approved plan in a new chat. The host then runs it only in a new chat; if that is unavailable or declined, Nothing executes and you must report the reason. Never substitute dispatch or manual execution for a requested new chat. Omit for the ordinary choice."},
			"reason":{"type":"string","description":"Short reason autonomous execution is appropriate for this approved plan."},
			"goal":{"type":"string","description":"One concise goal for the autonomous run."},
			"done_when":{"type":"array","items":{"type":"string"},"description":"Short checklist of completion criteria."},
			"constraints":{"type":"array","items":{"type":"string"},"description":"Honor approved boundaries. Do not invent approval gates for ordinary approved work. Escalate real user-input blockers, changes beyond approved scope or constraints, high-risk/security/destructive boundaries, and explicitly user-required checkpoints. Preserve tool permission gates."},
			"review_points":{"type":"array","items":{"type":"string"},"description":"Risk and decision monitoring areas, not approval checkpoints: resolve routine in-scope choices, record meaningful decisions, and continue. Escalate genuine blockers and scope, risk, or explicitly user-required boundaries under the approved brief and autonomous-run protocol; preserve tool permission gates."}
		},
		"required":["goal"]
	}`)
}
func (requestAutonomousExecutionCap) Execute(ctx context.Context, call *capabilities.Call) (*capabilities.Result, error) {
	var a requestAutonomousExecutionArgs
	if len(call.Args) > 0 {
		if err := json.Unmarshal(call.Args, &a); err != nil {
			return nil, fmt.Errorf("request_autonomous_execution: parse args: %w", err)
		}
	}
	switch strings.TrimSpace(a.Destination) {
	case "":
	case DestinationNewChat:
		// Reaching the capability means the host did not route this call to a
		// new chat (an in-place approval or a preauthorized call). Refuse.
		return nil, fmt.Errorf("request_autonomous_execution: the user asked for a new chat, and this approval cannot start one. %s", NewChatNotStartedAdvice)
	default:
		return nil, fmt.Errorf("request_autonomous_execution: unknown destination %q; omit it or use %q", a.Destination, DestinationNewChat)
	}
	msg, err := enterAutonomousMode(ctx, call, autonomousEntryRequest{
		Reason:         a.Reason,
		Goal:           a.Goal,
		DoneWhen:       a.DoneWhen,
		Constraints:    a.Constraints,
		ReviewPoints:   a.ReviewPoints,
		SourcePlanPath: a.PlanPath,
		SourceSpecPath: a.SpecPath,
		ErrPrefix:      "request_autonomous_execution",
	})
	if err != nil {
		return nil, err
	}
	parts := []string{"Autonomous execution approved for the plan.", msg}
	if effort := strings.TrimSpace(a.Effort); effort != "" {
		parts = append(parts, "Effort: "+effort)
	}
	if summary := strings.TrimSpace(a.Summary); summary != "" {
		parts = append(parts, "Summary: "+summary)
	}
	if spec := strings.TrimSpace(a.SpecPath); spec != "" {
		parts = append(parts, "Spec: "+spec)
	}
	if plan := strings.TrimSpace(a.PlanPath); plan != "" {
		parts = append(parts, "Plan: "+plan)
	}
	return &capabilities.Result{Type: capabilities.ResultText, Text: strings.Join(parts, "\n")}, nil
}
