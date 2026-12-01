package server

import (
	"context"
	"errors"
	"io"
	"path/filepath"
	"strings"
	"testing"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/chatroute"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/credentialtest"
	"cercano/source/server/internal/secrets"
	"cercano/source/server/pkg/config"
)

type phase4RouteSQLite interface {
	conversation.Store
	chatroute.Store
	SetChatRouteResult(context.Context, string, *chatroute.Route) conversation.StorageResult
}

type phase4RouteStore struct {
	phase4RouteSQLite
	afterCommit func() error
}

// Both interfaces write to SQLite before the probe intercepts the acknowledgement.
func (s phase4RouteStore) SetChatRoute(ctx context.Context, id string, route *chatroute.Route) error {
	return s.SetChatRouteResult(ctx, id, route).Err
}

func (s phase4RouteStore) SetChatRouteResult(ctx context.Context, id string, route *chatroute.Route) conversation.StorageResult {
	r := s.phase4RouteSQLite.SetChatRouteResult(ctx, id, route)
	if r.Evidence() == conversation.OutcomeCommitted {
		if err := s.afterCommit(); err != nil {
			return conversation.NewStorageResult(conversation.OutcomeUnknown, err)
		}
	}
	return r
}

func TestPhase4SessionModelScopedRouteDrain(t *testing.T) {
	for _, action := range []string{"set", "clear"} {
		for _, mode := range []string{"success", "lost-storage-ack", "lost-response", "independent-unknown"} {
			t.Run(action+"/"+mode, func(t *testing.T) {
				credentialtest.Enable(t)
				h := newPhase1CloseHarness(t)
				id := h.old.Conversation
				route := chatroute.Route{Profile: "deepinfra", Model: "exact-model"}
				req := chatroute.Request{Action: action}
				sqlite := h.a.coexistence.store.(phase4RouteSQLite)
				if action == "clear" {
					if err := sqlite.SetChatRoute(h.stale, id, &route); err != nil {
						t.Fatal(err)
					}
				} else {
					req.Profile, req.Model = route.Profile, route.Model
				}
				committed := make(chan struct{})
				ack, allowAck := phase1Barrier()
				defer allowAck()
				lost := &conversation.MutationError{Err: errors.New("injected loss of route storage acknowledgement")}
				st := phase4RouteStore{phase4RouteSQLite: sqlite, afterCommit: func() error {
					close(committed)
					<-ack
					if mode == "lost-storage-ack" {
						return lost
					}
					return nil
				}}
				dir := t.TempDir()
				s := NewServerWithLogs(agent.NewAgent(nil, nil, agent.WithPersistentStore(st)), nil, nil, nil, nil, filepath.Join(dir, "routing"), filepath.Join(dir, "failures"))
				s.coexistence = h.a.coexistence
				h.a = s
				t.Cleanup(func() { _ = s.Shutdown() })
				cfg := config.Defaults()
				cfg.CloudProfiles = []config.CloudProfile{{Name: route.Profile, Provider: "deepinfra", Flavor: "chat_completions", Model: "default-model", BaseURL: "https://example.invalid/v1"}}
				s.SetConfigPersistence("", cfg)
				keys := secrets.NewMemory()
				if err := keys.Set("deepinfra", "fixture-key"); err != nil {
					t.Fatal(err)
				}
				s.SetSecrets(keys)
				cleanup := make(chan struct{})
				s.coexistence.options.Cleanup = func(context.Context, broker.Owner) error {
					close(cleanup)
					return nil
				}
				h.serve(t)
				ctx, work, err := s.beginForegroundTurn(foregroundBinding(h.ctx, h.old), id)
				if err != nil || work == nil || work.scope == nil {
					t.Fatalf("foreground scope: %v %v", work, err)
				}
				var unknown int
				if mode == "independent-unknown" {
					other, err := work.scope.RegisterWrite(conversation.RequireWrite)
					if err != nil {
						t.Fatal(err)
					}
					if err := other.Record(conversation.StorageResult{}); err != nil {
						t.Fatal(err)
					}
					unknown++
				}
				result := make(chan error, 1)
				go func() {
					_, err := s.sessionModel(ctx, id, req)
					executionErr := err
					if mode == "lost-response" && err == nil {
						// Simulate losing delivery after the successful callback.
						executionErr = io.ErrClosedPipe
					}
					if gated := work.check(); (gated != nil) != (mode == "lost-storage-ack") {
						t.Errorf("unexpected route response gate: %v", gated)
					}
					work.finishResult(executionErr)
					result <- err
				}()
				phase1Wait(t, h.ctx, committed, "route commit")
				if d := work.ticket.Diagnostic(); d.Scope.UnreportedWrites != 1 || d.Scope.UnknownWrites != unknown {
					t.Errorf("route write not registered before storage returned: %+v", d)
				}
				h.closeTerminal(t)
				h.durable(t, "owned", h.old.Host, h.old.Epoch)
				checkRoute := func() {
					t.Helper()
					got, err := h.b.coexistence.store.(chatroute.Store).ChatRoute(h.ctx, id)
					if err != nil || (action == "clear" && got != nil) || (action == "set" && (got == nil || *got != route)) {
						t.Fatalf("unexpected durable route: %+v %v", got, err)
					}
				}
				checkRoute()
				allowAck()
				var wantErr error
				if mode == "lost-storage-ack" {
					wantErr = lost
					unknown++
				}
				select {
				case err := <-result:
					if err != wantErr {
						t.Fatalf("route callback error = %v, want identical %v", err, wantErr)
					}
				case <-h.ctx.Done():
					t.Fatal(h.ctx.Err())
				}
				blocked := unknown != 0
				if d := work.ticket.Diagnostic(); !d.Scope.Sealed || d.OriginalOwner != h.old || d.Unresolved != blocked || d.Scope.UnknownWrites != unknown || d.Scope.UnreportedWrites != 0 || d.Scope.RequiredWritesPending != 0 {
					t.Fatalf("incorrect sealed route scope: %+v", d)
				}
				if !blocked {
					phase1Wait(t, h.ctx, cleanup, "source teardown")
					s.coexistence.mu.Lock()
					s.coexistence.mu.Unlock()
					h.durable(t, "released", h.old.Host, h.old.Epoch)
				}
				h.resume(t, blocked)
				if !blocked {
					// Try to reverse the committed change using the old store-bound capability.
					staleReq := chatroute.Request{Action: "clear"}
					if action == "clear" {
						staleReq = chatroute.Request{Action: "set", Profile: route.Profile, Model: route.Model}
					}
					// Attach accounting only: this must not refresh the stale capability.
					var recorded int
					var proof conversation.StorageResult
					var gated error
					stale := conversation.WithForegroundAccounting(h.stale, &conversation.ForegroundAccounting{
						BeginWrite: func(policy conversation.WritePolicy) (func(conversation.StorageResult) error, error) {
							return func(r conversation.StorageResult) error {
								recorded++
								proof = r
								if got := policy.Disposition(r); got != conversation.WriteAbandoned {
									t.Errorf("stale refusal disposition: %v", got)
								}
								return nil
							}, nil
						},
						Fail: func(err error) { gated = err },
					})
					_, err := s.sessionModel(stale, id, staleReq)
					if err == nil || !strings.Contains(err.Error(), "closed or foreign-store ownership capability") {
						t.Fatalf("stale route write should be rejected by the storage fence: %v", err)
					}
					if recorded != 1 || proof.Evidence() != conversation.OutcomeNotEntered || proof.Err != err || gated != nil {
						t.Fatalf("stale route refusal: recorded=%d evidence=%v storage error=%v response gate=%v", recorded, proof.Evidence(), proof.Err, gated)
					}
					checkRoute()
				}
			})
		}
	}
}
