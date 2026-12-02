package server

import (
	"context"
	"fmt"
	"strings"
	"testing"
	"time"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/compaction"
	"cercano/source/server/internal/compactiongen"
	"cercano/source/server/internal/compactor"
	"cercano/source/server/internal/contextmeter"
	"cercano/source/server/internal/conversation"
	cfgsvc "cercano/source/server/internal/hostsvc/config"
	persistsvc "cercano/source/server/internal/hostsvc/persistence"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/recap"
	"cercano/source/server/pkg/config"
)

// Hold the acknowledgement after a real save. A separate append can report
// uncertainty on this same job before the save returns its own evidence.
type acceptedCompactionStore struct {
	conversation.Store
	callback, lost bool
	entered        chan struct{}
	proceed        <-chan struct{}
}

func (s acceptedCompactionStore) hold(ctx context.Context, id string, r conversation.StorageResult) conversation.StorageResult {
	if r.Err != nil {
		return r
	}
	if s.callback {
		if err := s.Store.Append(ctx, conversation.Turn{ConversationID: id, Role: "assistant", Content: "callback"}); err != nil {
			return conversation.NewStorageResult(conversation.OutcomeUnknown, err)
		}
		persistsvc.ReportWriteFailure(ctx, context.Canceled, broker.CauseTurnWrite)
	}
	close(s.entered)
	<-s.proceed
	if s.lost {
		return conversation.NewStorageResult(conversation.OutcomeUnknown, context.Canceled)
	}
	return r
}
func (s acceptedCompactionStore) SaveCompaction(ctx context.Context, c conversation.Compaction) error {
	return s.hold(ctx, c.ConversationID, conversation.NewStorageResult(conversation.OutcomeUnknown, s.Store.SaveCompaction(ctx, c))).Err
}
func (s acceptedCompactionStore) SaveContextUsage(ctx context.Context, u conversation.ContextUsage) error {
	return s.SaveContextUsageResult(ctx, u).Err
}
func (s acceptedCompactionStore) SaveContextUsageResult(ctx context.Context, u conversation.ContextUsage) conversation.StorageResult {
	return s.hold(ctx, u.ConversationID, s.Store.(interface {
		SaveContextUsageResult(context.Context, conversation.ContextUsage) conversation.StorageResult
	}).SaveContextUsageResult(ctx, u))
}
func TestPhase5InstalledAcceptedCompaction(t *testing.T) {
	for _, tc := range []struct {
		name                       string
		checkpoint, lost, callback bool
		unknown                    int
	}{
		{"callback-hold", false, false, false, 0},
		{"clean", false, false, false, 0},
		{"callback", false, false, true, 1},
		{"usage", false, true, false, 1},
		{"usage-and-callback", false, true, true, 2},
		{"checkpoint", true, true, false, 1},
		{"checkpoint-and-callback", true, true, true, 2},
	} {
		t.Run(tc.name, func(t *testing.T) {
			h := newPhase1CloseHarness(t)
			st := h.a.coexistence.store
			id := h.old.Conversation
			for i := 0; i < 12; i++ {
				if err := st.Append(h.stale, conversation.Turn{ID: fmt.Sprint(i), CreatedAt: time.Unix(int64(100+i), 0), ConversationID: id, Role: "user", Content: strings.Repeat("context evidence ", 500)}); err != nil {
					t.Fatal(err)
				}
			}
			proceed, finish := phase1Barrier()
			wrap := acceptedCompactionStore{st, tc.callback, tc.lost, make(chan struct{}), proceed}
			ag := agent.NewAgent(nil, nil, agent.WithPersistentStore(wrap))
			h.a.agent = ag
			h.a.persistSvc = persistsvc.New(ag, cfgsvc.New("", config.Config{}, nil), func() string { return "fixture" }, nil, nil, nil, nil, nil)
			cleanup := make(chan struct{})
			h.a.coexistence.options.Cleanup = func(context.Context, broker.Owner) error { close(cleanup); return nil }
			h.a.installPreparedScheduling(ag, func(conversation.Store) (*recap.Generator, *compactiongen.Generator) {
				var store compactiongen.Store = st
				if tc.checkpoint {
					store = wrap
				}
				g := compactiongen.New(store, func(context.Context, []llm.Message) (compaction.StructuredSummary, error) {
					return compaction.StructuredSummary{Goal: "checkpoint"}, nil
				}, compactor.Config{ActivationFloorTokens: 100, SegmentTokens: 1000, VerbatimRecent: 2}, contextmeter.Default(), 0)
				g.SetEnabled(true)
				h.a.persistSvc.SetCompactionGenerator(g)
				if tc.name == "callback-hold" {
					g.SetContextUsageFn(func(context.Context, string, int, int) { close(wrap.entered); <-proceed })
				}
				return nil, g
			})
			h.serve(t)
			defer func() { finish(); h.a.preparedScheduling.close() }()
			ctx := WithPreparedTaskOwnership(h.ctx, h.old, h.a.coexistence.owners[id])
			if err := ag.ScheduleCompactionContext(ctx, id); err != nil {
				t.Fatal(err)
			}
			phase1Wait(t, h.ctx, wrap.entered, "held storage or callback")
			h.closeTerminal(t)
			h.durable(t, "owned", h.old.Host, h.old.Epoch)
			tickets := h.a.coexistence.admission.Snapshot(h.old).Tickets
			if len(tickets) != 1 || tickets[0].OriginalOwner != h.old {
				t.Fatalf("wrong admission: %+v", tickets)
			}
			ticket := tickets[0]
			prior := 0
			if tc.callback {
				prior = 1
			}
			open := 1
			if tc.name == "callback-hold" {
				open = 0
			}
			h.resume(t, true)
			if ticket.Scope.OutstandingJoins != 1 || ticket.Scope.UnreportedWrites != open || ticket.Scope.UnknownWrites != prior {
				t.Errorf("entered save: want root, %d open attempts and %d independent unknown: %+v", open, prior, ticket)
			}
			finish()
			h.a.preparedScheduling.close()
			saved, err := st.GetCompaction(h.ctx, id)
			if err != nil || saved.FrozenThrough == 0 {
				t.Fatalf("checkpoint %+v %v", saved, err)
			}
			_, usage, err := st.GetContextUsage(h.ctx, id)
			if err != nil || usage != (!tc.checkpoint && tc.name != "callback-hold") {
				t.Fatalf("usage=%v %v", usage, err)
			}
			if tc.unknown == 0 {
				phase1Wait(t, h.ctx, cleanup, "cleanup")
				h.a.coexistence.mu.Lock()
				h.a.coexistence.mu.Unlock()
				h.resume(t, false)
				return
			}
			tickets = h.a.coexistence.admission.Snapshot(h.old).Tickets
			if len(tickets) != 1 || tickets[0].ID != ticket.ID || !tickets[0].Scope.Sealed || tickets[0].Scope.UnknownWrites != tc.unknown {
				t.Fatalf("want %d independent unknowns on same sealed ticket: %+v", tc.unknown, tickets)
			}
			h.resume(t, true)
		})
	}
}
