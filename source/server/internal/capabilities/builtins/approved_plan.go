package builtins

import (
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"os"
	"path/filepath"
	"regexp"
	"strings"

	"cercano/source/server/internal/conversation"
)

// planApprovedMessage opens every successful request_plan_approval result. The
// approval record, when there is one, is always the very next line, ahead of
// any model-written text, so a summary cannot imitate it.
const planApprovedMessage = "Plan approved. Left planning mode; normal implementation tools are available. Before beginning implementation, call request_autonomous_execution with a concise autonomous run brief from the approved spec.md/plan.md. That single follow-up asks: \"Plan approved. Execute it autonomously with this run brief?\" If the user says yes, autonomous mode starts from that approval; if no, proceed step-by-step under the executing-plans protocol."

const (
	approvedCommitPrefix = "Approved plan commit: "
	approvedDigestPrefix = "Approved plan sha256: "
)

var (
	commitIDPattern = regexp.MustCompile(`^(?:[0-9a-f]{40}|[0-9a-f]{64})$`)
	digestPattern   = regexp.MustCompile(`^[0-9a-f]{64}$`)
)

// ApprovedPlan identifies exactly what the user approved. One of Commit (Git
// projects) or Digest (projects without Git) is set.
type ApprovedPlan struct {
	EffortDir string // efforts/<slug>
	SpecPath  string // project-relative
	PlanPath  string // project-relative
	Commit    string
	Digest    string
}

// ParseApprovedPlan reads the record from a successful request_plan_approval
// call. ok is false for results without one, including older results.
func ParseApprovedPlan(args json.RawMessage, result string) (plan ApprovedPlan, ok bool) {
	lines := strings.SplitN(result, "\n", 3)
	if len(lines) < 2 || lines[0] != planApprovedMessage {
		return plan, false
	}
	if v, found := strings.CutPrefix(lines[1], approvedCommitPrefix); found && commitIDPattern.MatchString(v) {
		plan.Commit = v
	} else if v, found := strings.CutPrefix(lines[1], approvedDigestPrefix); found && digestPattern.MatchString(v) {
		plan.Digest = v
	} else {
		return ApprovedPlan{}, false
	}
	var a requestPlanApprovalArgs
	if json.Unmarshal(args, &a) != nil {
		return ApprovedPlan{}, false
	}
	dir, err := normalizeEffortDir(a.Effort)
	if err != nil {
		return ApprovedPlan{}, false
	}
	plan.EffortDir = dir
	plan.SpecPath = planningDocOrDefault(a.SpecPath, dir+"/spec.md")
	plan.PlanPath = planningDocOrDefault(a.PlanPath, dir+"/plan.md")
	return plan, true
}

func planningDocOrDefault(explicit, fallback string) string {
	if explicit = strings.TrimSpace(explicit); explicit == "" {
		return fallback
	}
	return filepath.ToSlash(filepath.Clean(explicit))
}

// ExecutionRun builds the ledger run for a request_autonomous_execution call
// that names this plan. It refuses a call that names no plan or a different
// one. The caller supplies the conversation.
func (p ApprovedPlan) ExecutionRun(args json.RawMessage) (conversation.AutonomyRun, error) {
	const prefix = "request_autonomous_execution"
	var a requestAutonomousExecutionArgs
	if err := json.Unmarshal(args, &a); err != nil {
		return conversation.AutonomyRun{}, fmt.Errorf("%s: parse args: %w", prefix, err)
	}
	if strings.TrimSpace(a.Effort) == "" && strings.TrimSpace(a.PlanPath) == "" {
		return conversation.AutonomyRun{}, fmt.Errorf("%s: no plan named", prefix)
	}
	if strings.TrimSpace(a.Effort) != "" {
		if dir, err := normalizeEffortDir(a.Effort); err != nil || dir != p.EffortDir {
			return conversation.AutonomyRun{}, fmt.Errorf("%s: effort is not the approved one", prefix)
		}
	}
	if planningDocOrDefault(a.PlanPath, p.PlanPath) != p.PlanPath || planningDocOrDefault(a.SpecPath, p.SpecPath) != p.SpecPath {
		return conversation.AutonomyRun{}, fmt.Errorf("%s: plan files are not the approved ones", prefix)
	}
	return buildAutonomyRun(autonomousEntryRequest{
		Reason: a.Reason, Goal: a.Goal, DoneWhen: a.DoneWhen, Constraints: a.Constraints, ReviewPoints: a.ReviewPoints,
		SourcePlanPath: p.PlanPath, SourceSpecPath: p.SpecPath, ErrPrefix: prefix,
	}, prefix)
}

// PlanDigest fingerprints the two planning files under root. Symlinks are
// refused, as they are at approval.
func PlanDigest(root, specPath, planPath string) (string, error) {
	h := sha256.New()
	for _, p := range []string{specPath, planPath} {
		if err := requireRegularFile(root, p); err != nil {
			return "", err
		}
		data, err := os.ReadFile(filepath.Join(root, filepath.FromSlash(p)))
		if err != nil {
			return "", err
		}
		fmt.Fprintf(h, "%q %d\n", p, len(data))
		h.Write(data)
	}
	return hex.EncodeToString(h.Sum(nil)), nil
}
