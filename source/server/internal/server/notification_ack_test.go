package server

import (
	"context"
	"errors"
	"fmt"
	"testing"

	"cercano/source/server/internal/conversation"
	persistsvc "cercano/source/server/internal/hostsvc/persistence"
)

// Exercise the human-boundary caller separately from the integrated automatic
// callback fixture. A wrapped/joined proof is deliberately not release authority.
func TestNotificationAckHumanBoundary(t *testing.T) {
	for _, mode := range []string{"ack-pre-canceled", "ack-unknown-canceled", "ack-joined", "ack-lost-response", "ack-duplicate", "wrapped"} {
		t.Run(mode, func(t *testing.T) {
			s, owned, _, tasks := preparedWakeFixture(t)
			adapter := preCanceledAckStore{outcome: mode, Store: s.persistSvc.Store(), TaskStore: tasks, DispatchEventStore: s.persistSvc.Store().(conversation.DispatchEventStore)}
			var st conversation.Store = adapter
			if mode == "wrapped" {
				st = wrappedNotificationProof{preCanceledAckStore: adapter}
			}
			s.persistSvc = ackFailureService{Service: s.persistSvc, store: st}
			ctx := persistsvc.WithWriteFailure(owned, nil)
			s.handleCompletionBatch(ctx, "parent", []completionNotice{{TaskID: "one"}})
			safe := mode == "ack-pre-canceled" || mode == "ack-duplicate"
			if (persistsvc.WriteFailure(ctx) == nil) != safe {
				t.Fatalf("mode=%s failure=%v", mode, persistsvc.WriteFailure(ctx))
			}
			pending, err := tasks.PendingTasks(context.Background(), "parent")
			if err != nil {
				t.Fatal(err)
			}
			committed := mode == "ack-lost-response" || mode == "ack-duplicate"
			if (len(pending) == 0) != committed {
				t.Fatalf("pending=%+v", pending)
			}
			// A safe refusal on a later callback must not clear earlier uncertainty.
			if !safe {
				first := persistsvc.WriteFailure(ctx)
				s.persistSvc = ackFailureService{Service: s.persistSvc, store: preCanceledAckStore{outcome: "ack-pre-canceled", Store: adapter.Store, TaskStore: tasks}}
				s.handleCompletionBatch(ctx, "parent", []completionNotice{{TaskID: "one"}})
				if !errors.Is(persistsvc.WriteFailure(ctx), first) {
					t.Fatal("earlier uncertainty cleared")
				}
			}
		})
	}
}

type wrappedNotificationProof struct{ preCanceledAckStore }

func (s wrappedNotificationProof) HandleTaskNotification(ctx context.Context, parent, id string) error {
	return fmt.Errorf("wrapped: %w", s.preCanceledAckStore.HandleTaskNotification(ctx, parent, id))
}
