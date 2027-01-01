package conversation

import (
	"context"
	"errors"
	"fmt"
	"path/filepath"
	"time"
)

// ExecutionChat is an independent main conversation created to run a plan
// approved in SourceID.
type ExecutionChat struct {
	ID, SourceID string
	Title        string      // kept as chosen; generated titles never replace it
	ProjectDir   string      // used only when the source records no project folder
	WorkDir      string      // absolute; every turn of the chat works here
	Run          AutonomyRun // stored for ID, whatever conversation it names
}

// CreateExecutionChat stores the chat and its autonomy run together, or
// neither. The chat keeps the source's project (folder and named-project membership)
// and model choice, and records it as precursor. No turns, profile, or permission state is copied. It fails if
// ID exists or SourceID is not a main conversation. A coexistence store needs
// live capabilities for both conversations in ctx (WithOwnership).
func (s *sqliteStore) CreateExecutionChat(ctx context.Context, c ExecutionChat) error {
	if c.ID == "" || c.SourceID == "" || c.Title == "" || !filepath.IsAbs(c.WorkDir) {
		return errors.New("execution chat needs an id, source, title and absolute folder")
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	tx, err := s.beginOwned(ctx, nil, c.ID, c.SourceID)
	if err != nil {
		return err
	}
	defer tx.Rollback()
	now := time.Now().Unix()
	res, err := tx.ExecContext(ctx, `
		INSERT INTO conversations (id, title, title_source, project_dir, model, kind, precursor_id, started_at, last_turn_at, dev_work_dir)
		SELECT ?, ?, 'user', COALESCE(NULLIF(project_dir, ''), ?), model, 'main', id, ?, ?, ? FROM conversations WHERE id = ? AND kind = 'main'`,
		c.ID, c.Title, c.ProjectDir, now, now, filepath.Clean(c.WorkDir), c.SourceID)
	if err != nil {
		return fmt.Errorf("insert execution chat: %w", err)
	}
	if n, err := res.RowsAffected(); err != nil || n != 1 {
		return errors.Join(fmt.Errorf("source conversation %q is unavailable", c.SourceID), err)
	}
	if _, err := tx.ExecContext(ctx, `INSERT INTO conversation_chat_routes (conversation_id, profile, model) SELECT ?, profile, model FROM conversation_chat_routes WHERE conversation_id = ?`, c.ID, c.SourceID); err != nil {
		return fmt.Errorf("copy model choice: %w", err)
	}
	filed, err := tx.ExecContext(ctx, `INSERT INTO project_memberships (conversation_id, project_id) SELECT ?, project_id FROM project_memberships WHERE conversation_id = ?`, c.ID, c.SourceID)
	if err != nil {
		return fmt.Errorf("file execution chat: %w", err)
	}
	if n, err := filed.RowsAffected(); err != nil {
		return err
	} else if n > 0 {
		// Every membership change advances the revision other clients check.
		if s.coexistencePath != "" {
			if _, err := tx.ExecContext(ctx, `INSERT INTO project_admission VALUES(1)`); err != nil {
				return fmt.Errorf("admit project revision: %w", err)
			}
		}
		if _, err := tx.ExecContext(ctx, `UPDATE project_state SET revision = revision + 1 WHERE singleton = 1`); err != nil {
			return fmt.Errorf("advance project revision: %w", err)
		}
	}
	r := c.Run
	r.ConversationID = c.ID
	r = normalizeAutonomyRunForCreate(r)
	if _, err := tx.ExecContext(ctx, `
		INSERT INTO autonomy_runs (
			run_id, conversation_id, state, source_kind, source_plan_path, source_spec_path,
			brief_json, revisions_json, decisions_json, review_json, blocker_json, created_at, updated_at
		) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)`,
		r.RunID, r.ConversationID, r.State, r.SourceKind, r.SourcePlanPath, r.SourceSpecPath,
		r.BriefJSON, r.RevisionsJSON, r.DecisionsJSON, r.ReviewJSON, r.BlockerJSON,
		r.CreatedAt.Unix(), r.UpdatedAt.Unix()); err != nil {
		return fmt.Errorf("insert execution run: %w", err)
	}
	return tx.Commit()
}
