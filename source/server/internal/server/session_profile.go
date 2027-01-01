package server

import (
	"context"
	"fmt"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
)

// planningStore keeps planning mode across restarts. Autonomous mode has its
// own durable ledger, and no other profile is saved.
type planningStore interface {
	Planning(ctx context.Context, id string) (bool, error)
	SetPlanning(ctx context.Context, id string, on bool) error
}

func (s *Server) planningStore() planningStore {
	if s.persistSvc == nil {
		return nil
	}
	store, _ := s.persistSvc.Store().(planningStore)
	return store
}

// savePlanning records the mode with this host's own capability for the chat:
// the capability hooks that change profiles carry no request context.
func (s *Server) savePlanning(id string, on bool) error {
	store := s.planningStore()
	if store == nil || id == "" {
		return nil
	}
	ctx := context.Background()
	if l := s.coexistence; l != nil {
		l.mu.Lock()
		owner := l.owners[id]
		l.mu.Unlock()
		if owner == nil {
			return broker.ErrAdmissionStale
		}
		ctx = conversation.WithOwnership(ctx, owner)
	}
	if err := store.SetPlanning(ctx, id, on); err != nil {
		return fmt.Errorf("save planning mode: %w", err)
	}
	return nil
}

// restoreSessionProfile brings back the mode a chat was left in: planning if it
// was saved, else an unfinished autonomous run. It changes no permission mode or
// approval and starts no turn. After an error the fence is unknown, so callers
// must not run tools.
func (s *Server) restoreSessionProfile(ctx context.Context, id string) error {
	if s.profileBroker == nil || id == "" {
		return nil
	}
	if err := s.restorePlanning(ctx, id); err != nil {
		return err
	}
	s.restoreAutonomyProfileAtTurnStart(ctx, id)
	return nil
}

func (s *Server) restorePlanning(ctx context.Context, id string) error {
	store := s.planningStore()
	if store == nil {
		return nil
	}
	s.profileMu.Lock()
	defer s.profileMu.Unlock()
	// A cancelled request must not look like a missing fence.
	saved, err := store.Planning(context.WithoutCancel(ctx), id)
	if err != nil {
		return fmt.Errorf("read saved planning mode: %w", err)
	}
	plan := agent.PlanProfile().Name
	live := s.profileBroker.ActiveName(id)
	switch {
	case saved && live != plan:
		return s.applySessionProfile(id, plan)
	case !saved && live == plan && s.coexistence != nil:
		// The chat left planning on another host while this one kept running.
		return s.applySessionProfile(id, agent.DefaultProfileName)
	}
	return nil
}
