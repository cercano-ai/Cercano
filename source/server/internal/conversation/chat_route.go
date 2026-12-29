package conversation

import (
	"context"
	"database/sql"
	"errors"
	"fmt"

	"cercano/source/server/internal/chatroute"
)

func (s *sqliteStore) ChatRoute(ctx context.Context, id string) (*chatroute.Route, error) {
	var route chatroute.Route
	err := s.db.QueryRowContext(ctx, `SELECT profile, model FROM conversation_chat_routes WHERE conversation_id=?`, id).Scan(&route.Profile, &route.Model)
	if errors.Is(err, sql.ErrNoRows) {
		return nil, nil
	}
	if err != nil {
		return nil, err
	}
	if route.Profile == "" {
		// An exact route always names a profile, so this row is a followed tier.
		return &chatroute.Route{Tier: route.Model}, nil
	}
	return &route, nil
}

func (s *sqliteStore) SetChatRoute(ctx context.Context, id string, route *chatroute.Route) error {
	return s.SetChatRouteResult(ctx, id, route).Err
}

func (s *sqliteStore) SetChatRouteResult(ctx context.Context, id string, route *chatroute.Route) StorageResult {
	if id == "" {
		return notEntered(fmt.Errorf("conversation id required"))
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	if route == nil {
		return s.clearChatRouteResult(ctx, id)
	}
	var exists int
	if err := s.db.QueryRowContext(ctx, `SELECT 1 FROM conversations WHERE id=?`, id).Scan(&exists); err != nil {
		return notEntered(fmt.Errorf("conversation %q: %w", id, err))
	}
	profile, model := route.Profile, route.Model
	if route.Tier != "" {
		if profile != "" || model != "" {
			return notEntered(fmt.Errorf("a followed tier cannot name a profile or model"))
		}
		// Stored with no profile. An older agent rejects that row instead of
		// sending the tier name as a model.
		model = route.Tier
	} else if profile == "" || model == "" {
		return notEntered(fmt.Errorf("profile and model required"))
	}
	_, write := s.execTargetResult(ctx, id, `INSERT INTO conversation_chat_routes (conversation_id, profile, model) VALUES (?, ?, ?) ON CONFLICT(conversation_id) DO UPDATE SET profile=excluded.profile, model=excluded.model`, id, profile, model)
	return write
}

// Only CLEAR can prove this particular no-op: its exact target was authorized
// and the override was already absent in the same SQLite write transaction.
func (s *sqliteStore) clearChatRouteResult(ctx context.Context, id string) StorageResult {
	const deleteRoute = `DELETE FROM conversation_chat_routes WHERE conversation_id=?`
	if s.coexistencePath == "" {
		_, write := s.execTargetResult(ctx, id, deleteRoute, id)
		return write
	}
	tx, err := s.beginOwned(ctx, nil, id)
	if err != nil {
		return notEntered(err)
	}
	defer tx.Rollback()
	absent := verifiedPredicate(ctx, tx, `SELECT NOT EXISTS (SELECT 1 FROM conversation_chat_routes WHERE conversation_id=?)`, id)
	res, err := tx.ExecContext(ctx, deleteRoute, id)
	if err != nil {
		return abortMutation(ctx, tx, mutationError(err))
	}
	proof := OutcomeUnknown
	if n, err := res.RowsAffected(); err == nil {
		switch {
		case n > 0:
			proof = OutcomeCommitted
		case n == 0 && absent:
			proof = OutcomeNoOp
		}
	}
	write := commitMutation(ctx, tx, proof)
	if write.Err != nil {
		write.Err = &MutationError{Err: write.Err}
	}
	return write
}

var _ chatroute.Store = (*sqliteStore)(nil)
