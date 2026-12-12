package conversation

import (
	"context"
	"database/sql"
	"encoding/json"
	"errors"
	"fmt"
	"strings"
	"time"
)

// TaskStore is a host-only extension. Worker conversation proxies do not own
// independent tasks and do not acquire this persistence authority.
type TaskStore interface {
	InitTasks(context.Context) error
	InsertTask(context.Context, TaskRecord) error
	GetTask(context.Context, string, string) (TaskRecord, error)
	GetTaskByChild(context.Context, string, string) (TaskRecord, error)
	ListTasks(context.Context, string, int) ([]TaskRecord, error)
	StartTask(context.Context, string, string) error
	FinishTask(context.Context, TaskRecord) (bool, error)
	ReconcileTasks(context.Context) error
	PendingTasks(context.Context, string) ([]TaskRecord, error)
	ClaimTaskWake(context.Context, string, string) (bool, error)
	HandleTaskNotification(context.Context, string, string) error
}

// TaskRecord is durable execution state, distinct from a child transcript or
// tab visibility. ResultJSON contains the complete dispatch result, including
// partial output on failure. Interrupted work must never be replayed implicitly.
type TaskRecord struct {
	Evidence            *TaskExecutionEvidence `json:"evidence,omitempty"` // inspection-only; not persisted
	ID                  string                 `json:"id"`
	ParentID            string                 `json:"parent_id"`
	Status              string                 `json:"status"`
	Task                string                 `json:"task"`
	WorkDir             string                 `json:"work_dir"`
	ChildID             string                 `json:"child_id,omitempty"`
	ResultJSON          json.RawMessage        `json:"result,omitempty"`
	Error               string                 `json:"error,omitempty"`
	CreatedAt           time.Time              `json:"created_at"`
	UpdatedAt           time.Time              `json:"updated_at"`
	NotificationPending bool                   `json:"notification_pending"`
	WakeClaimed         bool                   `json:"wake_claimed"`
}

func (t TaskRecord) Terminal() bool {
	switch t.Status {
	case "completed", "failed", "stopped", "interrupted":
		return true
	}
	return false
}

// InitTasks is additive and idempotent. Reconciliation is deliberately separate:
// constructing a second accessor must not interrupt a live manager's tasks.
func (s *sqliteStore) InitTasks(ctx context.Context) error {
	if s.coexistencePath != "" {
		return fmt.Errorf("coexistence forbids global InitTasks; use prepared tasks and explicit ownership")
	}
	_, err := s.execOwned(ctx, `CREATE TABLE IF NOT EXISTS delegated_tasks (
 id TEXT PRIMARY KEY, parent_id TEXT NOT NULL, status TEXT NOT NULL,
 task TEXT NOT NULL, work_dir TEXT NOT NULL, child_id TEXT NOT NULL DEFAULT '',
 result_json TEXT NOT NULL DEFAULT 'null', error TEXT NOT NULL DEFAULT '',
 created_at INTEGER NOT NULL, updated_at INTEGER NOT NULL,
 notification_pending INTEGER NOT NULL DEFAULT 0, wake_claimed INTEGER NOT NULL DEFAULT 0
 ); CREATE INDEX IF NOT EXISTS delegated_tasks_parent ON delegated_tasks(parent_id, created_at);`)
	if err != nil {
		return err
	}
	// Keep normal initialization ownership-fenced, including marker races.
	_, err = s.execOwned(ctx, taskPauseMigrationSQL)
	if err != nil && !strings.Contains(err.Error(), "duplicate column name") {
		return err
	}
	return nil
}

const taskPauseMigrationSQL = `ALTER TABLE delegated_tasks ADD COLUMN pause_json TEXT NOT NULL DEFAULT ''`

// migrateTaskPause is the only schema change permitted during a declared-store
// reopen. It is additive and does not reconcile tasks or touch ownership. The
// startup callers hold SQLite writer admission; InitTasks also tolerates a
// duplicate column when another initializer has already added it.
func migrateTaskPause(ctx context.Context, db *sql.DB) error {
	exists, err := tableExists(db, "delegated_tasks")
	if err != nil || !exists {
		return err
	}
	_, err = db.ExecContext(ctx, taskPauseMigrationSQL)
	if err != nil && !strings.Contains(err.Error(), "duplicate column name") {
		return fmt.Errorf("migrate task pause: %w", err)
	}
	return nil
}

func (s *sqliteStore) InsertTask(ctx context.Context, t TaskRecord) error {
	return s.InsertTaskResult(ctx, t).Err
}

func (s *sqliteStore) InsertTaskResult(ctx context.Context, t TaskRecord) StorageResult {
	if t.ID == "" || t.ParentID == "" || t.Status != "accepted" {
		return notEntered(fmt.Errorf("invalid accepted task"))
	}
	_, write := s.execTargetResult(ctx, t.ParentID, `INSERT INTO delegated_tasks(id,parent_id,status,task,work_dir,child_id,created_at,updated_at) VALUES(?,?,?,?,?,?,?,?)`, t.ID, t.ParentID, t.Status, t.Task, t.WorkDir, t.ChildID, t.CreatedAt.UnixMilli(), t.UpdatedAt.UnixMilli())
	return write
}

var ErrTaskNotFound = errors.New("task not found in this conversation")

// ErrTaskWaitInterrupted reports that a Wait returned early because another
// task in the SAME conversation finished while the caller held the foreground
// turn. The waited task was not touched and is still running; its current
// record accompanies the error. The pending sibling completion is left for the
// host's normal completion-boundary machinery — this signal only releases the
// blocked wait and consumes nothing. The error text is also a stable wire
// marker for the worker task-control bridge, which cannot transport Go error
// identity across the process boundary.
var ErrTaskWaitInterrupted = errors.New("task wait interrupted: another task in this conversation completed; the waited task is still running")

func scanTask(row interface{ Scan(...any) error }) (TaskRecord, error) {
	var t TaskRecord
	var created, updated int64
	var result string
	err := row.Scan(&t.ID, &t.ParentID, &t.Status, &t.Task, &t.WorkDir, &t.ChildID, &result, &t.Error, &created, &updated, &t.NotificationPending, &t.WakeClaimed)
	if errors.Is(err, sql.ErrNoRows) {
		return t, ErrTaskNotFound
	}
	t.CreatedAt = time.UnixMilli(created)
	t.UpdatedAt = time.UnixMilli(updated)
	t.ResultJSON = json.RawMessage(result)
	return t, err
}

const taskColumns = `id,parent_id,status,task,work_dir,child_id,result_json,error,created_at,updated_at,notification_pending,wake_claimed`

func (s *sqliteStore) GetTask(ctx context.Context, parent, id string) (TaskRecord, error) {
	return scanTask(s.db.QueryRowContext(ctx, `SELECT `+taskColumns+` FROM delegated_tasks WHERE parent_id=? AND id=?`, parent, id))
}

// GetTaskByChild resolves transcript identity without conflating it with a task
// handle. Ownership remains scoped to the child's actual parent conversation.
func (s *sqliteStore) GetTaskByChild(ctx context.Context, parent, child string) (TaskRecord, error) {
	return scanTask(s.db.QueryRowContext(ctx, `SELECT `+taskColumns+` FROM delegated_tasks WHERE parent_id=? AND child_id=?`, parent, child))
}
func (s *sqliteStore) ListTasks(ctx context.Context, parent string, limit int) ([]TaskRecord, error) {
	if limit <= 0 || limit > 100 {
		limit = 100
	}
	rows, err := s.db.QueryContext(ctx, `SELECT `+taskColumns+` FROM delegated_tasks WHERE parent_id=? ORDER BY created_at DESC,id LIMIT ?`, parent, limit)
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	tasks := []TaskRecord{}
	for rows.Next() {
		t, err := scanTask(rows)
		if err != nil {
			return nil, err
		}
		tasks = append(tasks, t)
	}
	return tasks, rows.Err()
}
func (s *sqliteStore) StartTask(ctx context.Context, parent, id string) error {
	return s.StartTaskResult(ctx, parent, id).Err
}

func (s *sqliteStore) StartTaskResult(ctx context.Context, parent, id string) StorageResult {
	result, write := s.execMutation(ctx, true, parent, "SELECT parent_id FROM delegated_tasks WHERE id=?", id, `UPDATE delegated_tasks SET status='running',updated_at=? WHERE parent_id=? AND id=? AND status='accepted'`, time.Now().UnixMilli(), parent, id)
	if write.Err != nil {
		return write
	}
	n, err := result.RowsAffected()
	if err != nil {
		write.Err = err
		return write
	}
	if n != 1 {
		write.Err = fmt.Errorf("task not accepted")
		return write
	}
	return write
}

// FinishTask writes an outcome and its pending notification atomically. The
// first terminal outcome wins; duplicates cannot erase results or rearm wakes.
// TaskFinishOutcome distinguishes a verified first-terminal-wins no-op from
// an unexplained rejected transition. Proof is scoped to the fenced transaction.
type TaskFinishOutcome struct {
	Applied         bool
	AlreadyTerminal bool
}

// TaskOutcomeStore is optional: legacy adapters returning false,nil provide no
// evidence and must continue to block retirement.
type TaskOutcomeStore interface {
	FinishTaskWithOutcome(context.Context, TaskRecord) (TaskFinishOutcome, error)
}

func (s *sqliteStore) FinishTask(ctx context.Context, t TaskRecord) (bool, error) {
	outcome, err := s.FinishTaskWithOutcome(ctx, t)
	return outcome.Applied, err
}

// Preserve the launch root capability separately from worker write authority.
// Only the verifier failure transaction consumes it; ordinary writes remain fenced.
type suiteReportOwnerKey struct{}

func WithSuiteReportOwner(ctx context.Context, owner *Ownership) context.Context {
	if ctx.Value(suiteReportOwnerKey{}) != nil {
		return ctx
	}
	return context.WithValue(ctx, suiteReportOwnerKey{}, owner)
}

func (s *sqliteStore) FinishTaskWithOutcome(ctx context.Context, t TaskRecord) (TaskFinishOutcome, error) {
	outcome, r := s.FinishTaskResult(ctx, t)
	return outcome, r.Err
}

func (s *sqliteStore) FinishTaskResult(ctx context.Context, t TaskRecord) (TaskFinishOutcome, StorageResult) {
	empty := TaskFinishOutcome{}
	if !t.Terminal() {
		return empty, notEntered(fmt.Errorf("task outcome is not terminal"))
	}
	resultJSON := string(t.ResultJSON)
	if resultJSON == "" {
		resultJSON = "null"
	}
	if !json.Valid([]byte(resultJSON)) {
		return empty, notEntered(fmt.Errorf("invalid task result JSON"))
	}
	suiteFailure := strings.HasPrefix(t.ID, "suite_") && t.Status == "failed"
	if root, ok := ctx.Value(suiteReportOwnerKey{}).(*Ownership); suiteFailure && ok && root.conversation != t.ParentID {
		caps, _ := ctx.Value(ownershipContextKey{}).([]*Ownership)
		ctx = WithOwnership(ctx, append(append([]*Ownership(nil), caps...), root)...)
	}
	tx, err := s.beginOwned(ctx, nil, t.ParentID)
	if err != nil {
		return empty, notEntered(err)
	}
	defer tx.Rollback()
	var actual, status string
	if err := tx.QueryRowContext(ctx, "SELECT parent_id,status FROM delegated_tasks WHERE id=?", t.ID).Scan(&actual, &status); err != nil {
		return empty, notEntered(err)
	}
	if actual != t.ParentID {
		return empty, notEntered(fmt.Errorf("target conversation does not match stored owner"))
	}
	outcome := TaskFinishOutcome{}
	if (TaskRecord{Status: status}).Terminal() {
		// No UPDATE, result replacement, notification rearming, or claim reset.
		outcome.AlreadyTerminal = true
	} else {
		result, err := tx.ExecContext(ctx, `UPDATE delegated_tasks SET status=?,child_id=?,result_json=CASE WHEN ?='stopped' AND ?=1 AND pause_json<>'' THEN result_json ELSE ? END,error=?,updated_at=?,notification_pending=?,wake_claimed=0 WHERE parent_id=? AND id=? AND (status IN ('accepted','running') OR (status='safe_paused' AND ?='stopped'))`, t.Status, t.ChildID, t.Status, len(t.ResultJSON) == 0, resultJSON, t.Error, time.Now().UnixMilli(), !strings.HasPrefix(t.ID, "suite_"), t.ParentID, t.ID, t.Status)
		if err != nil {
			return empty, abortMutation(ctx, tx, mutationError(err))
		}
		n, err := result.RowsAffected()
		if err != nil {
			return empty, abortMutation(ctx, tx, mutationError(err))
		}
		outcome.Applied = n == 1
		// The deterministic verifier reports directly; do not schedule a model follow-up.
		if outcome.Applied && suiteFailure {
			var root string
			err := tx.QueryRowContext(ctx, `WITH RECURSIVE ancestors(id,parent_id) AS (
 SELECT id,parent_id FROM conversations WHERE id=? UNION SELECT c.id,c.parent_id FROM conversations c JOIN ancestors a ON c.id=a.parent_id
 ) SELECT id FROM ancestors WHERE parent_id=''`, t.ParentID).Scan(&root)
			if err != nil {
				return empty, abortMutation(ctx, tx, fmt.Errorf("resolve suite report destination: %w", err))
			}
			now := time.Now().Unix()
			if _, err = tx.ExecContext(ctx, `INSERT INTO turns(id,conversation_id,role,content,created_at) VALUES(?,?,'assistant',?,?)`, t.ID, root, t.Error, now); err != nil {
				return empty, abortMutation(ctx, tx, mutationError(err))
			}
			if _, err = tx.ExecContext(ctx, "UPDATE conversations SET last_turn_at=? WHERE id=?", now, root); err != nil {
				return empty, abortMutation(ctx, tx, mutationError(err))
			}
		}
	}
	// Even an otherwise proven no-op must not disguise an unknown commit result.
	proof := OutcomeUnknown
	if outcome.Applied {
		proof = OutcomeCommitted
	} else if outcome.AlreadyTerminal {
		proof = OutcomeNoOp
	}
	r := commitMutation(ctx, tx, proof)
	if r.Err != nil {
		r.Err = &MutationError{Err: r.Err}
		return empty, r
	}
	return outcome, r
}

// ReconcileTasks is called once when the owning host starts, never on attach.
func (s *sqliteStore) ReconcileTasks(ctx context.Context) error {
	if s.coexistencePath != "" {
		return fmt.Errorf("coexistence forbids global ReconcileTasks; use prepared tasks and explicit ownership")
	}
	_, err := s.execOwned(ctx, `UPDATE delegated_tasks SET status='interrupted',error='Agent restarted; unfinished execution was not replayed. Inspect partial work before retrying.',updated_at=?,notification_pending=(id NOT GLOB 'suite_*'),wake_claimed=0 WHERE status IN ('accepted','running')`, time.Now().UnixMilli())
	return err
}

// PendingTasks includes already-woken but unhandled outcomes. Wake claiming is
// independent of handling so a canceled notification turn cannot lose evidence.
func (s *sqliteStore) PendingTasks(ctx context.Context, parent string) ([]TaskRecord, error) {
	rows, err := s.db.QueryContext(ctx, `SELECT `+taskColumns+` FROM delegated_tasks WHERE parent_id=? AND notification_pending=1 ORDER BY created_at,id`, parent)
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	tasks := []TaskRecord{}
	for rows.Next() {
		t, err := scanTask(rows)
		if err != nil {
			return nil, err
		}
		tasks = append(tasks, t)
	}
	return tasks, rows.Err()
}
func (s *sqliteStore) ClaimTaskWake(ctx context.Context, parent, id string) (bool, error) {
	value, r := s.ClaimTaskWakeResult(ctx, parent, id)
	return value, r.Err
}

func (s *sqliteStore) ClaimTaskWakeResult(ctx context.Context, parent, id string) (bool, StorageResult) {
	result, write := s.execMutation(ctx, true, parent, "SELECT parent_id FROM delegated_tasks WHERE id=?", id, `UPDATE delegated_tasks SET wake_claimed=1 WHERE parent_id=? AND id=? AND notification_pending=1 AND wake_claimed=0`, parent, id)
	if write.Err != nil {
		return false, write
	}
	n, err := result.RowsAffected()
	write.Err = err
	return n == 1, write
}
func (s *sqliteStore) HandleTaskNotification(ctx context.Context, parent, id string) error {
	return s.HandleTaskNotificationResult(ctx, parent, id).Err
}

func (s *sqliteStore) HandleTaskNotificationResult(ctx context.Context, parent, id string) StorageResult {
	// This check is before any transaction or mutation. Never infer this proof
	// from beginOwned, statement, or commit errors after entry.
	if err := ctx.Err(); err != nil {
		return notEntered(&NotificationWriteRefused{Err: err})
	}
	_, r := s.execMutation(ctx, true, parent, "SELECT parent_id FROM delegated_tasks WHERE id=?", id, `UPDATE delegated_tasks SET notification_pending=0 WHERE parent_id=? AND id=?`, parent, id)
	return r
}

// ListSafePausedTasks enumerates only committed safe points. An empty parent is
// reserved for trusted startup discovery, not a model-facing task query.
func (s *sqliteStore) ListSafePausedTasks(ctx context.Context, parent string) ([]TaskRecord, error) {
	query := `SELECT ` + taskColumns + ` FROM delegated_tasks WHERE status='safe_paused'`
	var args []any
	if parent != "" {
		query += ` AND parent_id=?`
		args = append(args, parent)
	}
	rows, err := s.db.QueryContext(ctx, query+` ORDER BY created_at,id`, args...)
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	var tasks []TaskRecord
	for rows.Next() {
		t, err := scanTask(rows)
		if err != nil {
			return nil, err
		}
		tasks = append(tasks, t)
	}
	return tasks, rows.Err()
}
