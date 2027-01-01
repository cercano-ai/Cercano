package conversation

import (
	"context"
	"database/sql"
	"errors"
	"fmt"
	"strings"
	"time"
)

// migratePlanning adds the flag under startup's SQLite writer admission.
func migratePlanning(ctx context.Context, db *sql.DB) error {
	_, err := db.ExecContext(ctx, `ALTER TABLE conversations ADD COLUMN planning INTEGER NOT NULL DEFAULT 0`)
	if err != nil && !strings.Contains(err.Error(), "duplicate column name") {
		return fmt.Errorf("migrate conversation planning: %w", err)
	}
	return nil
}

// Planning reports whether the chat was left in planning mode. A chat that was
// never saved is not planning.
func (s *sqliteStore) Planning(ctx context.Context, id string) (bool, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	var on bool
	err := s.db.QueryRowContext(ctx, `SELECT planning FROM conversations WHERE id = ?`, id).Scan(&on)
	if errors.Is(err, sql.ErrNoRows) {
		return false, nil
	}
	return on, err
}

// SetPlanning records whether the chat is in planning mode. Planning can start
// before the first message, so turning it on creates a missing row; List hides
// that row until the chat has a turn. It stores no permission or approval.
func (s *sqliteStore) SetPlanning(ctx context.Context, id string, on bool) error {
	if id == "" {
		return errors.New("conversation id required")
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	if !on {
		_, err := s.execTarget(ctx, id, `UPDATE conversations SET planning = 0 WHERE id = ? AND planning <> 0`, id)
		return err
	}
	now := time.Now().Unix()
	_, err := s.execTarget(ctx, id, `
		INSERT INTO conversations (id, title_source, started_at, last_turn_at, planning)
		VALUES (?, 'auto', ?, ?, 1)
		ON CONFLICT(id) DO UPDATE SET planning = 1`, id, now, now)
	return err
}
