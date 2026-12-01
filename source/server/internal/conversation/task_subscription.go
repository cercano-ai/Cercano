package conversation

import (
	"context"
	"encoding/json"
	"time"
)

// TaskSubscriptionStore provides bounded pages for reconnectable observation.
// Both queries require the parent; child IDs supplied by clients never authorize
// access to another conversation's dispatch evidence.
type TaskSubscriptionStore interface {
	TaskSnapshotPage(context.Context, string, string) ([]TaskObservation, error)
	TaskProgressPage(context.Context, string, string, int64) ([]DispatchEvent, error)
}

// TaskObservation includes the persisted budget decision evidence for failed
// tasks. The pause envelope stays server-side and is not sent to clients.
type TaskObservation struct {
	TaskRecord
	PauseJSON json.RawMessage
}

const TaskSubscriptionPageSize = 128

// Observation alone follows the root's durable task tree. This is not used by
// task control: Inspect/Wait/Stop retain immediate-parent authorization.
const taskObservationTree = `WITH RECURSIVE descendants(id) AS (
 SELECT ?1 UNION SELECT c.id FROM conversations c JOIN descendants d ON c.parent_id=d.id
), tasks AS (
 SELECT id,parent_id,status,task,child_id,error,id AS path FROM delegated_tasks WHERE parent_id=?1
 UNION ALL
 SELECT t.id,t.parent_id,t.status,t.task,t.child_id,t.error,p.path || '/' || t.id FROM delegated_tasks t JOIN tasks p ON t.parent_id=p.child_id
), tree AS (
 SELECT * FROM tasks UNION ALL
 -- A synchronous delegate has a child conversation but no delegated task row.
 SELECT t.id,t.parent_id,t.status,t.task,t.child_id,t.error,t.id FROM delegated_tasks t
 JOIN descendants d ON d.id=t.parent_id WHERE t.id GLOB 'suite_*' AND NOT EXISTS (SELECT 1 FROM tasks WHERE tasks.id=t.id)
)`

func (s *sqliteStore) TaskSnapshotPage(ctx context.Context, parent, after string) ([]TaskObservation, error) {
	rows, err := s.db.QueryContext(ctx, taskObservationTree+`
 SELECT id,parent_id,status,task,child_id,error,
 CASE WHEN status='failed' THEN (SELECT d.pause_json FROM delegated_tasks d WHERE d.id=t.id) ELSE '' END
 FROM tree t WHERE path>COALESCE((SELECT path FROM tree WHERE id=?),'')
 AND ((id GLOB 'suite_*' AND status='failed') OR NOT EXISTS(SELECT 1 FROM conversations c WHERE c.id=t.child_id AND c.dismissed=1))
 ORDER BY path LIMIT ?`, parent, after, TaskSubscriptionPageSize)
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	out := make([]TaskObservation, 0)
	for rows.Next() {
		var task TaskObservation
		var pause string
		err := rows.Scan(&task.ID, &task.ParentID, &task.Status, &task.Task, &task.ChildID, &task.Error, &pause)
		if err != nil {
			return nil, err
		}
		task.PauseJSON = json.RawMessage(pause)
		out = append(out, task)
	}
	return out, rows.Err()
}

// Keep the authorized tree outside the event lookup. CROSS JOIN prevents SQLite
// from scanning all dispatch history before matching the requested task; each
// matching child instead uses the (conversation_id, seq) event index.
const taskProgressPageQuery = taskObservationTree + ` SELECT e.conversation_id,e.seq,e.kind,e.iteration,e.created_at,e.payload FROM tree t CROSS JOIN dispatch_events e ON t.child_id=e.conversation_id WHERE t.id=? AND e.seq>? AND e.kind IN ('dispatch_start','dispatch_done','note','model_response','tool_call','tool_result') ORDER BY e.seq LIMIT ?`

func (s *sqliteStore) TaskProgressPage(ctx context.Context, parent, id string, after int64) ([]DispatchEvent, error) {
	rows, err := s.db.QueryContext(ctx, taskProgressPageQuery, parent, id, after, TaskSubscriptionPageSize)
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	var out []DispatchEvent
	for rows.Next() {
		var ev DispatchEvent
		var created int64
		if err := rows.Scan(&ev.ConversationID, &ev.Seq, &ev.Kind, &ev.Iteration, &created, &ev.PayloadJSON); err != nil {
			return nil, err
		}
		ev.Timestamp = time.Unix(created, 0)
		out = append(out, ev)
	}
	return out, rows.Err()
}

var _ TaskSubscriptionStore = (*sqliteStore)(nil)
