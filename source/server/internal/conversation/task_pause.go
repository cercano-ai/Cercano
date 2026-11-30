package conversation

import (
	"context"
	"encoding/json"
	"fmt"
	"time"
)

// SafePauseStore is a host-internal CAS seam, not an approval API. Parent IDs
// and ledger request IDs are NOT credentials. Production callers must retain
// exact host ownership and authenticate their reviewer before invoking it.
// A claim changes status to running before returning executable bytes. Never
// retry a claimed checkpoint after a crash: normal reconciliation interrupts it.
type SafePauseStore interface {
	LoadSafePause(context.Context, string, string) (json.RawMessage, error)
	CommitSafePause(context.Context, string, string, json.RawMessage, json.RawMessage, json.RawMessage) (bool, error)
	ClaimSafePause(context.Context, string, string, json.RawMessage, json.RawMessage) (bool, error)
}

func (s *sqliteStore) LoadSafePause(ctx context.Context, parent, id string) (json.RawMessage, error) {
	var data string
	err := s.db.QueryRowContext(ctx, `SELECT pause_json FROM delegated_tasks WHERE parent_id=? AND id=? AND status='safe_paused'`, parent, id).Scan(&data)
	return json.RawMessage(data), err
}

// CommitSafePause commits continuation, ledger (including pending request),
// partial result and lifecycle in ONE conditional statement. expected is the
// previous claimed envelope, or empty for the initial running task. This fences
// stale owners from committing a newer continuation.
func (s *sqliteStore) CommitSafePause(ctx context.Context, parent, id string, expected, next, partial json.RawMessage) (bool, error) {
	value, r := s.CommitSafePauseResult(ctx, parent, id, expected, next, partial)
	return value, r.Err
}

func (s *sqliteStore) CommitSafePauseResult(ctx context.Context, parent, id string, expected, next, partial json.RawMessage) (bool, StorageResult) {
	if !json.Valid(next) || !json.Valid(partial) {
		return false, notEntered(fmt.Errorf("invalid safe pause payload"))
	}
	r, write := s.execMutation(ctx, true, parent, "SELECT parent_id FROM delegated_tasks WHERE id=?", id, `UPDATE delegated_tasks SET status='safe_paused',pause_json=?,result_json=?,updated_at=? WHERE parent_id=? AND id=? AND status='running' AND pause_json=?`, string(next), string(partial), time.Now().UnixMilli(), parent, id, string(expected))
	if write.Err != nil {
		return false, write
	}
	n, err := r.RowsAffected()
	write.Err = err
	return n == 1, write
}

// ClaimSafePause consumes precisely one pending envelope. next must include
// the approved cumulative ledger and a fresh single-owner nonce. A second
// claim cannot succeed, even with an identical decision. No automatic launch
// or retry is performed here. Stop can still terminate the running claim;
// callers must use their existing cancellation/ownership gates before tools.
func (s *sqliteStore) ClaimSafePause(ctx context.Context, parent, id string, expected, next json.RawMessage) (bool, error) {
	value, r := s.ClaimSafePauseResult(ctx, parent, id, expected, next)
	return value, r.Err
}

func (s *sqliteStore) ClaimSafePauseResult(ctx context.Context, parent, id string, expected, next json.RawMessage) (bool, StorageResult) {
	if !json.Valid(expected) || !json.Valid(next) {
		return false, notEntered(fmt.Errorf("invalid claim payload"))
	}
	r, write := s.execMutation(ctx, true, parent, "SELECT parent_id FROM delegated_tasks WHERE id=?", id, `UPDATE delegated_tasks SET status='running',pause_json=?,updated_at=? WHERE parent_id=? AND id=? AND status='safe_paused' AND pause_json=?`, string(next), time.Now().UnixMilli(), parent, id, string(expected))
	if write.Err != nil {
		return false, write
	}
	n, err := r.RowsAffected()
	write.Err = err
	return n == 1, write
}
