package server

import (
	"context"
	"encoding/json"
	"errors"
	"sync"
	"testing"
	"time"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/compactiongen"
	"cercano/source/server/internal/compactor"
	"cercano/source/server/internal/conversation"
	persistsvc "cercano/source/server/internal/hostsvc/persistence"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/recap"
	pb "cercano/source/server/pkg/proto"
	"google.golang.org/grpc/metadata"
)

func phase1Wait(t *testing.T, ctx context.Context, ch <-chan struct{}, phase string) {
	t.Helper()
	select {
	case <-ch:
	case <-ctx.Done():
		t.Fatalf("%s: %v", phase, ctx.Err())
	}
}

// A close-only barrier can be released on the normal path or during teardown.
func phase1Barrier() (<-chan struct{}, func()) {
	ch := make(chan struct{})
	var once sync.Once
	return ch, func() { once.Do(func() { close(ch) }) }
}

// The destination uses a separate SQLite connection and actual loopback resume.
// No force recovery, automatic reconciliation, or live host is involved.
type phase1CloseHarness struct {
	ctx          context.Context
	a, b         *Server
	old          broker.Owner
	stale        context.Context
	source, dest pb.AgentClient
	request      *pb.LifecycleControlRequest
}

func newPhase1CloseHarness(t *testing.T) *phase1CloseHarness {
	t.Helper()
	ctx, cancel := context.WithTimeout(t.Context(), 10*time.Second)
	t.Cleanup(cancel)
	a, b, _ := lifecycleFixture(t)
	old, err := a.Retain(ctx, "chat")
	if err != nil {
		t.Fatal(err)
	}
	stale, ticket, err := a.BeginRetainedWork(ctx, old, broker.PersistenceWork)
	if err != nil {
		t.Fatal(err)
	}
	if err := a.coexistence.store.EnsureConversation(stale, old.Conversation, "", "phase1"); err != nil {
		t.Fatal(err)
	}
	if err := ticket.Complete(); err != nil {
		t.Fatal(err)
	}
	return &phase1CloseHarness{ctx: ctx, a: a, b: b, old: old, stale: stale}
}

func (h *phase1CloseHarness) serve(t *testing.T) {
	t.Helper()
	source, src := serveCutoverFixture(t, h.a)
	dest, dst := serveCutoverFixture(t, h.b)
	setResumeSource(h.b, h.a, src)
	h.source, h.dest, h.request = source, dest, resumeRequest(h.b, dst)
}

func (h *phase1CloseHarness) closeTerminal(t *testing.T) {
	t.Helper()
	att, err := h.a.coexistence.admission.AttachTerminal(h.old, "terminal")
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { att.Detach() })
	ctx := metadata.NewOutgoingContext(h.ctx, metadata.Pairs("cercano-host-instance", h.old.Host, "cercano-conversation-id", h.old.Conversation, "cercano-ownership-epoch", h.old.Epoch, "cercano-terminal-attachment", "terminal"))
	id := h.a.coexistence.controlIdentity()
	reply, err := h.source.LifecycleRelease(ctx, &pb.LifecycleControlRequest{Target: id, Source: id, Owner: wireOwner(h.old)})
	if err != nil {
		// The ack means acceptance; a deferred durable commit reports
		// Pending=true honestly and is asserted by its own probe.
		t.Fatalf("terminal acknowledgement: %v %v", reply, err)
	}
}

func (h *phase1CloseHarness) durable(t *testing.T, state, host, epoch string) {
	t.Helper()
	row, err := conversation.ReadOwnership(h.ctx, h.b.coexistence.store, h.old.Conversation)
	if err != nil || row.State != state || row.Owner != host || row.Epoch != epoch {
		t.Fatalf("durable %s/%s/%s: %+v %v", state, host, epoch, row, err)
	}
}

func (h *phase1CloseHarness) resume(t *testing.T, blocked bool) broker.Owner {
	t.Helper()
	reply, err := h.dest.LifecycleResume(h.ctx, h.request)
	if blocked {
		if err == nil || reply.GetCurrentOwner() {
			t.Fatalf("blocked resume: %v %v", reply, err)
		}
		h.durable(t, "owned", h.old.Host, h.old.Epoch)
		return broker.Owner{}
	}
	fresh := reply.GetOwner()
	if err != nil || !reply.GetReady() || !reply.GetCurrentOwner() || fresh.GetHost() != "B" || fresh.GetEpoch() == "" || fresh.GetEpoch() == h.old.Epoch || fresh.GetConversation() != h.old.Conversation {
		t.Fatalf("fresh resume: %v %v", reply, err)
	}
	h.durable(t, "owned", fresh.GetHost(), fresh.GetEpoch())
	turn := conversation.Turn{ConversationID: h.old.Conversation, Role: "user", Content: "fresh-owner check"}
	if err := h.a.coexistence.store.Append(h.stale, turn); err == nil {
		t.Fatal("old capability wrote after resume")
	}
	owner := controlOwner(&pb.LifecycleControlRequest{Owner: fresh})
	ctx, ticket, err := h.b.BeginRetainedWork(h.ctx, owner, broker.PersistenceWork)
	if err != nil {
		t.Fatal(err)
	}
	if err := h.b.coexistence.store.Append(ctx, turn); err != nil {
		t.Fatal(err)
	}
	if err := ticket.Complete(); err != nil {
		t.Fatal(err)
	}
	return owner
}

func TestPhase1TerminalCloseResume(t *testing.T) {
	for _, tc := range []struct {
		name                         string
		lostAck, resumeDuringCleanup bool
	}{
		{name: "clean"},
		{name: "committed-lost-ack", lostAck: true},
		{name: "acquire-during-blocked-cleanup", resumeDuringCleanup: true},
	} {
		t.Run(tc.name, func(t *testing.T) {
			h := newPhase1CloseHarness(t)
			cleanupEntered, cleanupReturned := make(chan struct{}), make(chan struct{})
			cleanupGo, finishCleanup := phase1Barrier()
			h.a.coexistence.options.Cleanup = func(context.Context, broker.Owner) error {
				close(cleanupEntered)
				defer close(cleanupReturned)
				<-cleanupGo
				return nil
			}
			h.serve(t)
			defer func() {
				finishCleanup()
				// Join any cleanup in progress before fixture stores are closed.
				h.a.coexistence.mu.Lock()
				h.a.coexistence.mu.Unlock()
			}()
			ctx, ticket, err := h.a.BeginRetainedWork(h.ctx, h.old, broker.PersistenceWork)
			if err != nil {
				t.Fatal(err)
			}
			h.closeTerminal(t)
			h.durable(t, "owned", h.old.Host, h.old.Epoch)
			pre := h.a.coexistence.admission.Snapshot(h.old)
			if !pre.Draining || pre.Work[broker.PersistenceWork] != 1 || pre.UnresolvedWork != 0 {
				t.Fatalf("pending producer: %+v", pre)
			}
			if err := h.a.coexistence.store.Append(ctx, conversation.Turn{ConversationID: h.old.Conversation, Role: "assistant", Content: "durable result"}); err != nil {
				t.Fatal(err)
			}
			if tc.lostAck {
				persistsvc.ReportWriteFailure(ctx, errors.New("injected lost acknowledgement after real Append"), broker.CauseTurnWrite)
			}
			err = ticket.Complete()
			if tc.lostAck {
				snap := h.a.coexistence.admission.Snapshot(h.old)
				if !errors.Is(err, broker.ErrAdmissionBusy) || snap.UnresolvedWork != 1 || len(snap.Tickets) != 1 || snap.Tickets[0].OriginalOwner != h.old {
					t.Fatalf("uncertainty fence: %v %+v", err, snap)
				}
				h.resume(t, true)
			} else {
				if err != nil {
					t.Fatal(err)
				}
				phase1Wait(t, h.ctx, cleanupEntered, "cleanup entry")
				h.durable(t, "released", h.old.Host, h.old.Epoch)
				snap := h.a.coexistence.admission.Snapshot(h.old)
				if snap.Retained || snap.HostWork[broker.PersistenceWork] != 1 {
					t.Fatalf("cleanup still owns host ticket: %+v", snap)
				}
				var fresh broker.Owner
				if tc.resumeDuringCleanup {
					// Keep the gate closed through ordinary acquisition and both
					// write-fence checks. B must not wait for A's cleanup.
					fresh = h.resume(t, false)
					select {
					case <-cleanupReturned:
						t.Fatal("source cleanup returned before its barrier was released")
					default:
					}
					snap = h.a.coexistence.admission.Snapshot(h.old)
					if snap.Retained || snap.HostWork[broker.PersistenceWork] != 1 || snap.UnresolvedHostWork != 0 {
						t.Fatalf("source cleanup should still hold one pending host ticket after B acquired: %+v", snap)
					}
				}
				// Let cleanup finish, then synchronize with commitRelinquishLocked.
				finishCleanup()
				h.a.coexistence.mu.Lock()
				snap = h.a.coexistence.admission.Snapshot(h.old)
				h.a.coexistence.mu.Unlock()
				if snap.HostWork[broker.PersistenceWork] != 0 {
					t.Fatalf("cleanup leaked ticket: %+v", snap)
				}
				phase1Wait(t, h.ctx, cleanupReturned, "cleanup return")
				if tc.resumeDuringCleanup {
					h.durable(t, "owned", fresh.Host, fresh.Epoch)
					t.Log("B became ready under a different exact epoch and appended while A's cleanup held its host ticket; A's cleanup then drained without changing B's ownership")
				} else {
					h.resume(t, false)
				}
			}
			turns, err := h.b.coexistence.store.GetTurns(h.ctx, h.old.Conversation)
			want := 2
			if tc.lostAck {
				want = 1
			}
			if err != nil || len(turns) != want || turns[0].Content != "durable result" || (!tc.lostAck && turns[1].Content != "fresh-owner check") {
				t.Fatalf("durable turns: %v %v", turns, err)
			}
		})
	}
}

var phase1ReadErr = errors.New("injected initial read failure")

type phase1ReadStore struct {
	conversation.Store
	fail    string
	entered chan struct{}
	proceed <-chan struct{}
}

func (s phase1ReadStore) failAt(ctx context.Context, phase string) error {
	if s.fail != phase {
		return nil
	}
	close(s.entered)
	select {
	case <-s.proceed:
		return phase1ReadErr
	case <-ctx.Done():
		return ctx.Err()
	}
}
func (s phase1ReadStore) Get(ctx context.Context, id string) (conversation.Info, error) {
	if err := s.failAt(ctx, "info"); err != nil {
		return conversation.Info{}, err
	}
	return s.Store.Get(ctx, id)
}
func (s phase1ReadStore) GetTurns(ctx context.Context, id string) ([]conversation.Turn, error) {
	if err := s.failAt(ctx, "turns"); err != nil {
		return nil, err
	}
	return s.Store.GetTurns(ctx, id)
}
func (s phase1ReadStore) GetCompaction(ctx context.Context, id string) (conversation.Compaction, error) {
	if err := s.failAt(ctx, "state"); err != nil {
		return conversation.Compaction{}, err
	}
	return s.Store.GetCompaction(ctx, id)
}

func TestPhase1OwnedInitialRead(t *testing.T) {
	for _, tc := range []struct{ producer, phase string }{{"recap", "info"}, {"recap", "turns"}, {"compaction", "turns"}, {"compaction", "state"}} {
		t.Run(tc.producer+"/"+tc.phase, func(t *testing.T) {
			h := newPhase1CloseHarness(t)
			proceed, finishRead := phase1Barrier()
			st := phase1ReadStore{Store: h.a.coexistence.store, fail: tc.phase, entered: make(chan struct{}), proceed: proceed}
			if err := st.Store.Append(h.stale, conversation.Turn{ConversationID: h.old.Conversation, Role: "user", Content: "seed"}); err != nil {
				t.Fatal(err)
			}
			cleanup := make(chan struct{})
			h.a.coexistence.options.Cleanup = func(context.Context, broker.Owner) error { close(cleanup); return nil }
			h.serve(t)
			var done <-chan struct{}
			var outcome func() (error, error)
			var ticket *broker.WorkTicket
			if tc.producer == "recap" {
				g := recap.New(st, nil, 0, 10)
				defer func() { _ = g.Close(context.Background()) }()
				work, err := persistsvc.ScheduleOwnedRecap(h.ctx, g, h.old, h.a.BeginRetainedWork)
				if err != nil {
					t.Fatal(err)
				}
				done, ticket = work.Done, work.Ticket
				outcome = func() (error, error) { return work.Err, work.JoinErr }
			} else {
				g := compactiongen.New(st, nil, compactor.Config{}, regenerationTestTokenizer{}, 0)
				g.SetEnabled(true)
				defer func() { _ = g.Close(context.Background()) }()
				work, err := persistsvc.ScheduleOwnedCompaction(h.ctx, g, h.old, h.a.BeginRetainedWork)
				if err != nil {
					t.Fatal(err)
				}
				done, ticket = work.Done, work.Ticket
				outcome = func() (error, error) { return work.Err, work.JoinErr }
			}
			defer finishRead()
			phase1Wait(t, h.ctx, st.entered, "read entry")
			h.closeTerminal(t)
			h.durable(t, "owned", h.old.Host, h.old.Epoch)
			pending := h.a.coexistence.admission.Snapshot(h.old)
			if !pending.Draining || pending.UnresolvedWork != 0 || len(pending.Tickets) != 1 || pending.Tickets[0].OriginalOwner != h.old {
				t.Fatalf("read must remain joined to exact owner: %+v", pending)
			}
			finishRead()
			phase1Wait(t, h.ctx, done, "producer join")
			execErr, joinErr := outcome()
			if !errors.Is(execErr, phase1ReadErr) || joinErr != nil {
				t.Fatalf("read execution=%v, join=%v", execErr, joinErr)
			}
			if tc.producer == "compaction" {
				phase := broker.PhaseReadTurns
				if tc.phase == "state" {
					phase = broker.PhaseReadState
				}
				d := ticket.Diagnostic().FirstFailure
				if d.Phase != phase || d.Mutation != broker.MutationNeverEntered {
					t.Fatalf("read diagnostic: %+v", d)
				}
			}
			phase1Wait(t, h.ctx, cleanup, "release cleanup")
			h.a.coexistence.mu.Lock()
			h.a.coexistence.mu.Unlock()
			h.durable(t, "released", h.old.Host, h.old.Epoch)
			h.resume(t, false) // Includes stale-owner refusal and a fresh append.
		})
	}
}

func TestPhase1AssistantPersistence(t *testing.T) {
	for _, encoding := range []bool{true, false} {
		name := "scheduling"
		if encoding {
			name = "encoding"
		}
		t.Run(name, func(t *testing.T) {
			s, _, owner, _ := preparedWakeFixture(t, func(st conversation.Store) (*recap.Generator, *compactiongen.Generator) {
				g := recap.New(st, nil, time.Hour, 10)
				g.Fence() // Production registration refusal before admission or a timer.
				return g, nil
			})
			ctx, ticket, err := s.BeginRetainedWork(t.Context(), owner, broker.PersistenceWork)
			if err != nil {
				t.Fatal(err)
			}
			st := s.coexistence.store
			before, err := st.GetTurns(ctx, owner.Conversation)
			if err != nil {
				t.Fatal(err)
			}
			block := llm.Block{Type: llm.BlockText, Text: "persisted before scheduling"}
			cause, want := broker.CauseScheduling, len(before)+1
			if encoding {
				block = llm.Block{Type: llm.BlockToolUse, ToolInput: json.RawMessage(`{"broken":`)}
				cause, want = broker.CauseTurnEncoding, len(before)
			}
			s.persistSvc.PersistTurn(ctx, owner.Conversation, llm.Message{Role: llm.RoleAssistant, Blocks: []llm.Block{block}})
			failure := persistsvc.WriteFailure(ctx)
			var marshal *json.MarshalerError
			if encoding && !errors.As(failure, &marshal) || !encoding && !errors.Is(failure, context.Canceled) {
				t.Fatalf("unexpected failure: %v", failure)
			}
			after, err := st.GetTurns(ctx, owner.Conversation)
			if err != nil || len(after) != want {
				t.Fatalf("durable turns: %d -> %d want %d: %v", len(before), len(after), want, err)
			}
			err = ticket.Complete()
			snap := s.coexistence.admission.Snapshot(owner)
			if !errors.Is(err, broker.ErrAdmissionBusy) || snap.UnresolvedWork != 1 || len(snap.Tickets) != 1 || snap.Tickets[0].FirstUnresolvedReason != cause {
				t.Fatalf("false blocker: %v %+v", err, snap)
			}
		})
	}
}

// CompactNow is reachable synchronously at the generator boundary, not from a
// current synchronous server request handler. Keep the busy retry debounced
// until Close cancels it; no timer duration is used to order the assertions.
func TestPhase1CompactNow(t *testing.T) {
	for _, mode := range []string{"busy", "empty", "read-turns", "read-state"} {
		t.Run(mode, func(t *testing.T) {
			h := newPhase1CloseHarness(t)
			proceed, finishRead := phase1Barrier()
			st := phase1ReadStore{Store: h.a.coexistence.store, fail: "turns", entered: make(chan struct{}), proceed: proceed}
			if mode == "empty" || mode == "read-state" {
				st.fail = "state"
			}
			if mode == "read-state" {
				if err := st.Store.Append(h.stale, conversation.Turn{ConversationID: h.old.Conversation, Role: "user", Content: "seed"}); err != nil {
					t.Fatal(err)
				}
			}
			g := compactiongen.New(st, nil, compactor.Config{}, regenerationTestTokenizer{}, time.Hour)
			g.SetEnabled(true)
			defer func() {
				if err := g.Close(context.Background()); err != nil {
					t.Error(err)
				}
			}()
			defer finishRead()
			if mode != "busy" {
				finishRead()
				err := g.CompactNow(h.ctx, h.old.Conversation)
				if mode == "empty" {
					if err != nil || g.IsCompacting(h.old.Conversation) {
						t.Fatalf("empty: %v (no work should be queued)", err)
					}
				} else if !errors.Is(err, phase1ReadErr) || g.IsCompacting(h.old.Conversation) {
					t.Fatalf("read failure: %v (no retry should be queued)", err)
				}
				return
			}
			done := make(chan error, 1)
			go func() { done <- g.CompactNow(h.ctx, h.old.Conversation) }()
			phase1Wait(t, h.ctx, st.entered, "first pass holds claim")
			if err := g.CompactNow(h.ctx, h.old.Conversation); err != nil {
				t.Fatalf("busy call returned %v, want baseline nil despite not running", err)
			}
			finishRead()
			select {
			case err := <-done:
				if !errors.Is(err, phase1ReadErr) || !g.IsCompacting(h.old.Conversation) {
					t.Fatalf("busy call did not leave a pending legacy retry: first pass %v", err)
				}
			case <-h.ctx.Done():
				t.Fatal(h.ctx.Err())
			}
		})
	}
}
