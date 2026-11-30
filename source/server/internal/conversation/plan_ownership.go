package conversation

import (
	"context"
	"database/sql"
	"encoding/json"
	"errors"
	"fmt"
	"path/filepath"
)

// PlanOwnership is an effort-specific execution handoff, not a process cwd.
// PlanPath and SpecPath are relative to SourceRoot; ExecutionPlan is absolute.
// Approval hashes remain unchanged as execution progresses.
type PlanOwnership struct {
	ConversationID     string `json:"conversation_id"`
	SourceRoot         string `json:"source_root"`
	PlanPath           string `json:"plan_path"`
	SpecPath           string `json:"spec_path"`
	PlanHash           string `json:"plan_hash"`
	SpecHash           string `json:"spec_hash"`
	ExecutionWorkspace string `json:"execution_workspace,omitempty"`
	ExecutionPlan      string `json:"execution_plan,omitempty"`
	ReconciledPlanHash string `json:"reconciled_plan_hash,omitempty"`
	ReconciliationNote string `json:"reconciliation_note,omitempty"`
}

// PlanOwnershipStore is optional on AutonomyLedger implementations. Workers
// proxy it through the same acknowledged, host-owned persistence channel.
type PlanOwnershipStore interface {
	GetPlanOwnership(context.Context, string, string) (PlanOwnership, error)
	PutPlanOwnership(context.Context, PlanOwnership) error
}

func (s *sqliteStore) PutPlanOwnership(ctx context.Context, p PlanOwnership) error {
	if p.ConversationID == "" || p.PlanPath == "" {
		return errors.New("plan ownership requires conversation and plan identity")
	}
	raw, err := json.Marshal(p)
	if err != nil {
		return err
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	_, err = s.execTarget(ctx, p.ConversationID, `INSERT INTO execution_plan_ownership (conversation_id, plan_path, ownership_json) VALUES (?, ?, ?) ON CONFLICT(conversation_id, plan_path) DO UPDATE SET ownership_json=excluded.ownership_json`, p.ConversationID, p.PlanPath, string(raw))
	return err
}

// Inherit only through persisted dispatch ancestry; callers cannot supply an
// arbitrary parent ID. Sibling/main conversations never see each other's plans.
func (s *sqliteStore) GetPlanOwnership(ctx context.Context, id, plan string) (PlanOwnership, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	seen := map[string]bool{}
	for id != "" && !seen[id] {
		seen[id] = true
		rows, err := s.db.QueryContext(ctx, `SELECT ownership_json FROM execution_plan_ownership WHERE conversation_id=?`, id)
		if err != nil {
			return PlanOwnership{}, err
		}
		var found *PlanOwnership
		for rows.Next() {
			var raw string
			if err = rows.Scan(&raw); err != nil {
				break
			}
			var p PlanOwnership
			if err = json.Unmarshal([]byte(raw), &p); err != nil {
				break
			}
			key := filepath.Clean(plan)
			if key == p.PlanPath || key == filepath.Join(p.SourceRoot, p.PlanPath) || key == p.ExecutionPlan {
				copy := p
				found = &copy
			}
		}
		if err == nil {
			err = rows.Err()
		}
		rows.Close()
		if err != nil {
			return PlanOwnership{}, err
		}
		if found != nil {
			return *found, nil
		}
		var parent string
		err = s.db.QueryRowContext(ctx, `SELECT COALESCE(parent_id, '') FROM conversations WHERE id=?`, id).Scan(&parent)
		if errors.Is(err, sql.ErrNoRows) {
			break
		}
		if err != nil {
			return PlanOwnership{}, fmt.Errorf("plan owner ancestry: %w", err)
		}
		id = parent
	}
	return PlanOwnership{}, sql.ErrNoRows
}
