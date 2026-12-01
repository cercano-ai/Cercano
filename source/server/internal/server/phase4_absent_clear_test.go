package server

import (
	"context"
	"path/filepath"
	"testing"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/chatroute"
)

func TestPhase4ScopedAbsentRouteClearReleases(t *testing.T) {
	h := newPhase1CloseHarness(t)
	id := h.old.Conversation
	dir := t.TempDir()
	s := NewServerWithLogs(agent.NewAgent(nil, nil, agent.WithPersistentStore(h.a.coexistence.store)), nil, nil, nil, nil, filepath.Join(dir, "routing"), filepath.Join(dir, "failures"))
	s.coexistence = h.a.coexistence
	h.a = s
	t.Cleanup(func() { _ = s.Shutdown() })
	cleanup := make(chan struct{})
	s.coexistence.options.Cleanup = func(context.Context, broker.Owner) error {
		close(cleanup)
		return nil
	}
	h.serve(t)
	checkAbsent := func() {
		t.Helper()
		route, err := h.b.coexistence.store.(chatroute.Store).ChatRoute(h.ctx, id)
		if err != nil || route != nil {
			t.Fatalf("expected no durable override: %v %v", route, err)
		}
	}
	checkAbsent()
	ctx, work, err := s.beginForegroundTurn(foregroundBinding(h.ctx, h.old), id)
	if err != nil || work == nil || work.scope == nil {
		t.Fatalf("foreground scope: %v %v", work, err)
	}
	defer work.finish()
	h.closeTerminal(t)
	h.durable(t, "owned", h.old.Host, h.old.Epoch)
	state, err := s.sessionModel(ctx, id, chatroute.Request{Action: "clear"})
	gate := work.check()
	work.finishResult(err)
	checkAbsent()
	d := work.ticket.Diagnostic()
	if d.Unresolved {
		h.resume(t, true)
		t.Fatalf("authorized absent CLEAR falsely retained owner and blocked ordinary resume: clear=%v gate=%v diagnostic=%+v", err, gate, d)
	}
	if err != nil || gate != nil || state.Override != nil || !d.Scope.Sealed || d.Scope.UnreportedWrites != 0 || d.Scope.UnknownWrites != 0 || d.Scope.RequiredWritesPending != 0 {
		t.Fatalf("expected settled no-op: state=%+v clear=%v gate=%v diagnostic=%+v", state, err, gate, d)
	}
	phase1Wait(t, h.ctx, cleanup, "source teardown")
	s.coexistence.mu.Lock()
	s.coexistence.mu.Unlock()
	h.durable(t, "released", h.old.Host, h.old.Epoch)
	h.resume(t, false)
	checkAbsent()
}
