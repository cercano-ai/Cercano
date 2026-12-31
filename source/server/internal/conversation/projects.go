package conversation

import (
	"context"
	"database/sql"
	"errors"
	"fmt"
)

// projectSchema is purely additive: no existing column (including project_dir
// or dev_work_dir) is read, rewritten or repurposed, and no chat is filed.
// Deleting a project cascades only to its memberships, never to conversations.
// project_state is a singleton revision counter used for optimistic conflict
// checks; INSERT OR IGNORE never resets an advanced revision on reopen.
const projectSchema = `CREATE TABLE IF NOT EXISTS projects (
 id TEXT PRIMARY KEY,
 name TEXT NOT NULL,
 default_dir TEXT NOT NULL DEFAULT ''
);
CREATE TABLE IF NOT EXISTS project_memberships (
 conversation_id TEXT PRIMARY KEY,
 project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS idx_project_memberships_project ON project_memberships(project_id);
CREATE TABLE IF NOT EXISTS project_state (
 singleton INTEGER PRIMARY KEY,
 revision INTEGER NOT NULL
);
INSERT OR IGNORE INTO project_state (singleton, revision) VALUES (1, 0);
CREATE TABLE IF NOT EXISTS project_actions (
 seq INTEGER PRIMARY KEY AUTOINCREMENT,
 actor TEXT NOT NULL,
 action_id TEXT NOT NULL,
 kind TEXT NOT NULL,
 request_digest TEXT NOT NULL,
 label TEXT NOT NULL,
 revision_before INTEGER NOT NULL,
 revision_after INTEGER NOT NULL,
 images_json TEXT NOT NULL,
 result_json TEXT NOT NULL,
 undoes INTEGER NOT NULL DEFAULT 0,
 undone_by INTEGER NOT NULL DEFAULT 0,
 created_at INTEGER NOT NULL,
 UNIQUE(actor, action_id)
);
CREATE INDEX IF NOT EXISTS idx_project_actions_undo ON project_actions(actor, undone_by, seq);`

// migrateProjects adds the project tables under the caller's writer admission.
func migrateProjects(ctx context.Context, db *sql.DB) error {
	if _, err := db.ExecContext(ctx, projectSchema); err != nil {
		return fmt.Errorf("migrate projects: %w", err)
	}
	return nil
}

// projectTables are store-global organizational state. In coexistence mode
// every write to them requires the admission row that only beginProjectChange
// inserts, after which the revision is advanced in the same transaction.
// project_memberships is additionally conversation-owned (see ownedTables).
// project_actions is the durable action history (see project_actions.go).
var projectTables = []string{"projects", "project_memberships", "project_state", "project_actions"}

func projectAdmissionCheck() string {
	return `SELECT CASE WHEN NOT EXISTS (SELECT 1 FROM project_admission) THEN RAISE(ABORT,'project write requires a project change transaction') END;`
}

// ErrProjectRevisionConflict reports that the stored project revision no
// longer matches the caller's expected revision. Nothing was written.
var ErrProjectRevisionConflict = errors.New("project revision conflict")

// projectChange is one project action: a single writer transaction in which
// the revision has already been advanced by exactly one. Callers apply their
// DML through Tx, then commit or rollback. It is not safe for concurrent use.
type projectChange struct {
	tx       *sql.Tx
	revision int64 // revision after this change commits
	done     bool
	filing   bool // project_filing was inserted; must not outlive the tx
}

// ProjectRevision reads the current project revision.
func (s *sqliteStore) ProjectRevision(ctx context.Context) (int64, error) {
	var revision int64
	err := s.db.QueryRowContext(ctx, `SELECT revision FROM project_state WHERE singleton=1`).Scan(&revision)
	return revision, err
}

// beginProjectChange starts a project action. expected must equal the stored
// revision. The compare-and-advance is the first write, so writer admission is
// taken before any other read in the transaction. In coexistence mode the
// conversation fence is installed with the capabilities from WithOwnership;
// members lists every conversation whose membership this action changes and
// each requires a live capability. Project-only actions need none.
// Any error means nothing was entered (OutcomeNotEntered); the transaction is
// already rolled back.
func (s *sqliteStore) beginProjectChange(ctx context.Context, expected int64, members ...string) (*projectChange, error) {
	var tx *sql.Tx
	var err error
	if s.coexistencePath == "" {
		if err = ctx.Err(); err != nil {
			return nil, err
		}
		tx, err = s.db.BeginTx(ctx, nil)
	} else {
		caps, _ := ctx.Value(ownershipContextKey{}).([]*Ownership)
		targets := members
		filing, _ := ctx.Value(projectFilingKey{}).(*Ownership)
		if filing != nil {
			if !containsOwnership(caps, filing) {
				return nil, fmt.Errorf("project filing grant requires its admitting capability")
			}
			// The admitting chat's live, durably owned capability is the
			// authority; members' own capabilities are not required.
			targets = []string{filing.conversation}
		}
		tx, err = s.beginFenced(ctx, nil, caps, targets...)
		if err == nil && filing != nil {
			if _, err = tx.ExecContext(ctx, `INSERT INTO project_filing VALUES(1)`); err != nil {
				tx.Rollback()
				return nil, err
			}
		}
	}
	if err != nil {
		return nil, err
	}
	if s.coexistencePath != "" {
		if _, err = tx.ExecContext(ctx, `INSERT INTO project_admission VALUES(1)`); err != nil {
			tx.Rollback()
			return nil, err
		}
	}
	res, err := tx.ExecContext(ctx, `UPDATE project_state SET revision=revision+1 WHERE singleton=1 AND revision=?`, expected)
	if err != nil {
		tx.Rollback()
		return nil, mutationError(err)
	}
	if n, err := res.RowsAffected(); err != nil || n != 1 {
		tx.Rollback()
		if err == nil {
			err = ErrProjectRevisionConflict
		}
		return nil, err
	}
	return &projectChange{tx: tx, revision: expected + 1, filing: s.coexistencePath != "" && ctx.Value(projectFilingKey{}) != nil}, nil
}

type projectFilingKey struct{}

// WithProjectFiling grants a project change permission to write
// project_memberships rows of any chat (filing only: move, batch, delete
// project, Undo). admitting must be the live capability of the chat whose
// exact attached terminal was admitted; it must also be in WithOwnership and
// is verified durably owned inside the transaction. It authorizes no other
// conversation-owned write and changes no chat's ownership.
func WithProjectFiling(ctx context.Context, admitting *Ownership) context.Context {
	if admitting == nil {
		return ctx
	}
	return context.WithValue(ctx, projectFilingKey{}, admitting)
}

func containsOwnership(caps []*Ownership, o *Ownership) bool {
	for _, c := range caps {
		if c == o {
			return true
		}
	}
	return false
}

// ReplayProjectConversation reports a recorded CreateProjectConversation
// result for the same action, without writing or acquiring anything, so a
// retry can be answered before any new-chat ownership is taken.
func (s *sqliteStore) ReplayProjectConversation(ctx context.Context, req ProjectRequest, conversationID, projectID, requestedDir string) (ProjectActionResult, StorageResult, bool) {
	if err := validateIdentity(req.Actor, req.ActionID); err != nil {
		return ProjectActionResult{}, notEntered(err), true
	}
	prior, err := lookupAction(ctx, s.db, req.Actor, req.ActionID)
	if err != nil {
		return ProjectActionResult{}, notEntered(err), true
	}
	if prior == nil {
		return ProjectActionResult{}, StorageResult{}, false
	}
	res, r := replay(prior, requestDigest("create_chat", []any{req.ExpectedRevision, conversationID, projectID, requestedDir}))
	return res, r, true
}

// Tx is the action's transaction; use it for every statement of the action.
func (c *projectChange) Tx() *sql.Tx { return c.tx }

// Revision is the revision the store holds once commit succeeds.
func (c *projectChange) Revision() int64 { return c.revision }

// commit makes the whole action durable at once. An acknowledged failure is
// reported as OutcomeUnknown, matching commitMutation.
func (c *projectChange) commit(ctx context.Context) (int64, StorageResult) {
	c.done = true
	if c.filing {
		// The filing grant lives on the shared connection's temp table; clear
		// it in the same transaction so it never survives the commit. A
		// rollback then also returns to this cleared state.
		if _, err := c.tx.ExecContext(ctx, `DELETE FROM project_filing`); err != nil {
			return 0, abortMutation(ctx, c.tx, err)
		}
	}
	r := commitMutation(ctx, c.tx, OutcomeCommitted)
	if r.Err != nil {
		return 0, r
	}
	return c.revision, r
}

// rollback abandons the action, including its revision advance. It is a
// no-op after commit, so callers may defer it.
func (c *projectChange) rollback(ctx context.Context, cause error) StorageResult {
	if c.done {
		return NewStorageResult(OutcomeNotEntered, cause)
	}
	c.done = true
	return abortMutation(ctx, c.tx, cause)
}
