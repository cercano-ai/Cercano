package builtins

import (
	"context"
	"crypto/sha256"
	"database/sql"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"strings"

	"cercano/source/server/internal/capabilities"
	"cercano/source/server/internal/conversation"
)

func planDigest(path string) (string, error) {
	b, err := os.ReadFile(path)
	if err != nil {
		return "", err
	}
	return fmt.Sprintf("%x", sha256.Sum256(b)), nil
}

func ownershipStore(call *capabilities.Call) (conversation.PlanOwnershipStore, error) {
	s, ok := call.Svc.Autonomy.(conversation.PlanOwnershipStore)
	if !ok && call.ConversationID != "" {
		return nil, errors.New("execution plan ownership persistence unavailable; restore the host conversation store before continuing")
	}
	return s, nil
}

func recordApprovedPlan(ctx context.Context, call *capabilities.Call, a requestPlanApprovalArgs) error {
	s, err := ownershipStore(call)
	if err != nil {
		return err
	}
	if s == nil {
		return nil
	}
	effort, err := normalizeEffortDir(a.Effort)
	if err != nil {
		return err
	}
	plan, err := resolvePlanningDocPath(call.WorkDir, effort, a.PlanPath, "plan.md")
	if err != nil {
		return err
	}
	spec, err := resolvePlanningDocPath(call.WorkDir, effort, a.SpecPath, "spec.md")
	if err != nil {
		return err
	}
	root, err := filepath.Abs(call.WorkDir)
	if err != nil {
		return err
	}
	ph, err := planDigest(filepath.Join(root, plan))
	if err != nil {
		return err
	}
	sh, err := planDigest(filepath.Join(root, spec))
	if err != nil {
		return err
	}
	return s.PutPlanOwnership(ctx, conversation.PlanOwnership{ConversationID: call.ConversationID, SourceRoot: root, PlanPath: plan, SpecPath: spec, PlanHash: ph, SpecHash: sh})
}

// resolveExecutionPlan never changes the process cwd or copies document bytes.
// An explicit workspace is the binding operation; subsequent calls (including
// delegated calls) use durable ownership instead of the caller's working dir.
func resolveExecutionPlan(ctx context.Context, call *capabilities.Call, a planSetStatusArgs) (string, error) {
	s, err := ownershipStore(call)
	if err != nil {
		return "", err
	}
	key := filepath.Clean(strings.TrimSpace(a.PlanPath))
	if s == nil && a.ExecutionWorkspace == "" {
		// Anonymous legacy callers have no durable conversation identity.
		return resolvePath(call.WorkDir, a.PlanPath), nil
	}
	var p conversation.PlanOwnership
	if s != nil {
		p, err = s.GetPlanOwnership(ctx, call.ConversationID, key)
		if err != nil && !errors.Is(err, sql.ErrNoRows) {
			return "", err
		}
	}
	if p.PlanPath == "" {
		// No approval record: explicitly select the current branch/non-Git workspace.
		// Anonymous direct callers retain their existing, non-persistent path API.
		if a.ExecutionWorkspace == "" && call.ConversationID != "" {
			return "", fmt.Errorf("no execution ownership for %s; pass execution_workspace explicitly (the current workspace is valid for current-branch/non-Git execution)", key)
		}
		root, err := filepath.Abs(resolvePath(call.WorkDir, a.ExecutionWorkspace))
		if err != nil {
			return "", err
		}
		rel := key
		if filepath.IsAbs(rel) {
			rel, err = filepath.Rel(root, rel)
			if err != nil {
				return "", err
			}
		}
		if rel == ".." || strings.HasPrefix(rel, ".."+string(filepath.Separator)) {
			return "", fmt.Errorf("plan_path must be inside the explicitly selected execution_workspace %s", root)
		}
		// A new workspace's absolute path cannot match the recorded source or
		// execution paths. Recheck its relative effort identity (including parent
		// ancestry) before creating ownership, or a delegate could shadow its
		// parent's record and a parent could discard the approval hashes.
		if s != nil && rel != key {
			p, err = s.GetPlanOwnership(ctx, call.ConversationID, rel)
			if err != nil && !errors.Is(err, sql.ErrNoRows) {
				return "", err
			}
		}
		if p.PlanPath == "" {
			if err := requireRegularFile(root, rel); err != nil {
				return "", err
			}
			hash, err := planDigest(filepath.Join(root, rel))
			if err != nil {
				return "", err
			}
			p = conversation.PlanOwnership{ConversationID: call.ConversationID, SourceRoot: root, PlanPath: rel, PlanHash: hash}
		}
	}
	if a.ExecutionWorkspace != "" {
		workspace, err := filepath.Abs(resolvePath(call.WorkDir, a.ExecutionWorkspace))
		if err != nil {
			return "", err
		}
		if p.ConversationID != call.ConversationID && workspace != p.ExecutionWorkspace {
			return "", fmt.Errorf("inherited execution ownership must be bound/rebound by parent conversation %s; use its execution plan %s", p.ConversationID, p.ExecutionPlan)
		}
		target := filepath.Join(workspace, p.PlanPath)
		if err := requireRegularFile(workspace, p.PlanPath); err != nil {
			return "", fmt.Errorf("execution plan missing or unsafe at %s; new worktrees must inherit committed planning docs; reconcile the selected workspace explicitly: %w", target, err)
		}
		if p.SpecPath != "" {
			if err := requireRegularFile(workspace, p.SpecPath); err != nil {
				return "", err
			}
			hash, err := planDigest(filepath.Join(workspace, p.SpecPath))
			if err != nil {
				return "", err
			}
			if hash != p.SpecHash {
				return "", fmt.Errorf("selected workspace spec diverges from approval: reconcile %s with approved %s before binding", filepath.Join(workspace, p.SpecPath), filepath.Join(p.SourceRoot, p.SpecPath))
			}
		}
		hash, err := planDigest(target)
		if err != nil {
			return "", err
		}
		// Reasserting an existing binding must allow ordinary execution progress.
		if target != p.ExecutionPlan && hash != p.PlanHash && (a.ReconciledPlanHash != hash || strings.TrimSpace(a.ReconciliationNote) == "") {
			return "", fmt.Errorf("selected execution plan %s diverges from approval; read and reconcile both copies without overwriting, then supply reconciled_plan_hash=%s and reconciliation_note describing the reconciliation", target, hash)
		}
		if filepath.IsAbs(key) && key != target {
			return "", fmt.Errorf("%s is not the selected execution plan; use plan_path=%s or relative plan_path=%s", key, target, p.PlanPath)
		}
		if target != p.ExecutionPlan {
			p.ReconciledPlanHash, p.ReconciliationNote = a.ReconciledPlanHash, a.ReconciliationNote
		}
		p.ExecutionWorkspace, p.ExecutionPlan = workspace, target
		if s != nil && p.ConversationID == call.ConversationID {
			if err := s.PutPlanOwnership(ctx, p); err != nil {
				return "", err
			}
		}
	}
	if p.ExecutionPlan == "" {
		if call.ConversationID == "" {
			return resolvePath(call.WorkDir, a.PlanPath), nil
		}
		return "", fmt.Errorf("approved plan %s is not bound; select execution_workspace explicitly before mutation (current workspace is valid); no additional human approval is required", p.PlanPath)
	}
	if filepath.IsAbs(key) && key != p.ExecutionPlan {
		return "", fmt.Errorf("%s is the approval copy, not the bound execution plan; use plan_path=%s or relative plan_path=%s", key, p.ExecutionPlan, p.PlanPath)
	}
	if err := requireRegularFile(p.ExecutionWorkspace, p.PlanPath); err != nil {
		return "", err
	}
	return p.ExecutionPlan, nil
}
