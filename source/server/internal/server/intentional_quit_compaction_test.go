package server

import (
	"context"
	"errors"
	"fmt"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/compaction"
	"cercano/source/server/internal/compactiongen"
	"cercano/source/server/internal/compactor"
	"cercano/source/server/internal/contextmeter"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/recap"
	"cercano/source/server/pkg/agentclient"
	pb "cercano/source/server/pkg/proto"
)

// Start at the same pinned-client release used by the CLI's intentional close,
// not at generator shutdown, transport disconnect, or a synthetic attachment.
func TestIntentionalQuitCancelsCompaction(t *testing.T) {
	t.Run("active-provider", func(t *testing.T) {
		// The sibling enters first; do not require a detached provider to inherit
		// arbitrary values (especially ownership) from the scheduling context.
		var first atomic.Bool
		entered := make(chan struct{})
		canceled := make(chan error, 1)
		allowReturn := make(chan struct{})
		returned := make(chan struct{})
		stopSibling := make(chan struct{})
		siblingCtx := make(chan context.Context, 1)
		teardown := make(chan struct{})
		s, owned, owner := quitCompactionFixture(t, 0, func(run context.Context, _ []llm.Message) (compaction.StructuredSummary, error) {
			if first.CompareAndSwap(false, true) {
				siblingCtx <- run
				select {
				case <-teardown:
				case <-stopSibling:
				}
				return compaction.StructuredSummary{}, context.Canceled
			}
			defer close(returned)
			close(entered)
			select {
			case <-run.Done():
				canceled <- run.Err()
			case <-teardown:
				return compaction.StructuredSummary{}, context.Canceled
			}
			select {
			case <-allowReturn:
			case <-teardown:
			}
			return compaction.StructuredSummary{Goal: "stale A result"}, nil
		})
		defer close(teardown)
		ctx, stop := context.WithTimeout(t.Context(), 10*time.Second)
		defer stop()
		client := attachQuitCompactionClient(t, ctx, s, owner)

		sibling, err := s.Retain(ctx, "quit-compaction-sibling")
		if err != nil {
			t.Fatal(err)
		}
		s.coexistence.mu.Lock()
		siblingCap := s.coexistence.owners[sibling.Conversation]
		s.coexistence.mu.Unlock()
		t.Cleanup(func() {
			// The shared fixture closes only its original owner's capability.
			// Join the generator before closing this extra one.
			_ = s.Shutdown()
			_ = siblingCap.Close()
		})
		seed, ticket, err := s.BeginRetainedWork(context.Background(), sibling, broker.PersistenceWork)
		if err != nil {
			t.Fatal(err)
		}
		seedQuitCompaction(t, s, seed, sibling.Conversation)
		if err := ticket.Complete(); err != nil {
			t.Fatal(err)
		}
		if err := s.agent.ScheduleCompactionContext(seed, sibling.Conversation); err != nil {
			t.Fatal(err)
		}
		var unrelated context.Context
		select {
		case unrelated = <-siblingCtx:
		case <-ctx.Done():
			t.Fatal("unrelated provider did not start:", ctx.Err())
		}
		if err := s.agent.ScheduleCompactionContext(owned, owner.Conversation); err != nil {
			t.Fatal(err)
		}
		select {
		case <-entered:
		case <-ctx.Done():
			t.Fatal("provider did not start:", ctx.Err())
		}
		closeRPC := make(chan error, 1)
		go func() { closeRPC <- client.ReleaseSession(ctx, s.coexistence.controlIdentity()) }()
		select {
		case err := <-canceled:
			if err != context.Canceled {
				t.Fatalf("provider context: got %v, want cancellation", err)
			}
		case <-time.After(2 * time.Second):
			t.Fatalf("intentional release did not cancel active provider before it was allowed to return (draining=%v)", s.coexistence.admission.Snapshot(owner).Draining)
		}
		select {
		case err := <-closeRPC:
			if err != nil {
				t.Fatal("intentional release:", err)
			}
		case <-ctx.Done():
			t.Fatal("intentional release did not return:", ctx.Err())
		}
		b := resumeQuitCompaction(t, s, owner)
		if err := unrelated.Err(); err != nil {
			t.Fatalf("quit canceled unrelated conversation's active provider: %v", err)
		}
		row, err := conversation.ReadOwnership(ctx, s.coexistence.store, sibling.Conversation)
		if err != nil || row.State != "owned" || row.Owner != sibling.Host || row.Epoch != sibling.Epoch {
			t.Fatalf("quit affected unrelated ownership: %+v, %v", row, err)
		}
		cap := b.coexistence.owners[owner.Conversation]
		fresh := conversation.WithOwnership(ctx, cap)
		want := conversation.Compaction{ConversationID: owner.Conversation, FrozenThrough: 107, ConsolidatedJSON: `{"goal":"B checkpoint"}`}
		if err := b.coexistence.store.SaveCompaction(fresh, want); err != nil {
			t.Fatal("B write before A returned:", err)
		}
		before, err := b.coexistence.store.GetCompaction(fresh, owner.Conversation)
		if err != nil || before.ConsolidatedJSON != want.ConsolidatedJSON {
			t.Fatalf("B checkpoint: %+v, %v", before, err)
		}
		close(allowReturn)
		<-returned
		// Join any authority-bearing continuation before inspecting B's row.
		close(stopSibling)
		s.preparedScheduling.close()
		after, err := b.coexistence.store.GetCompaction(fresh, owner.Conversation)
		if err != nil || after != before {
			t.Fatalf("late A result changed B checkpoint: %+v, %v", after, err)
		}
	})

	t.Run("pending-debounce", func(t *testing.T) {
		const debounce = time.Minute
		var calls atomic.Int32
		s, owned, owner := quitCompactionFixture(t, debounce, func(context.Context, []llm.Message) (compaction.StructuredSummary, error) {
			calls.Add(1)
			return compaction.StructuredSummary{}, context.Canceled
		})
		ctx, stop := context.WithTimeout(t.Context(), 10*time.Second)
		defer stop()
		client := attachQuitCompactionClient(t, ctx, s, owner)
		if err := s.agent.ScheduleCompactionContext(owned, owner.Conversation); err != nil {
			t.Fatal(err)
		}
		if got := s.coexistence.admission.Snapshot(owner).Work[broker.CallbackWork]; got != 1 {
			t.Fatalf("expected one admitted pending compaction, got %d", got)
		}
		if err := client.ReleaseSession(ctx, s.coexistence.controlIdentity()); err != nil {
			t.Fatal("intentional release:", err)
		}
		// The callback ticket spans the timer and any provider call. Durable
		// release well before debounce proves that admitted work has exited;
		// there is no need to wait out the minute to check its call count.
		resumeQuitCompaction(t, s, owner)
		if n := calls.Load(); n != 0 {
			t.Fatalf("pending compaction invoked provider %d times", n)
		}
	})
}

// Even a provider that observes cancellation can remain stuck returning a result.
func TestIntentionalShutdownStuckCompaction(t *testing.T) {
	entered, canceled, unblock := make(chan struct{}), make(chan struct{}), make(chan struct{})
	s, owned, owner := quitCompactionFixture(t, 0, func(ctx context.Context, _ []llm.Message) (compaction.StructuredSummary, error) {
		close(entered)
		<-ctx.Done()
		close(canceled)
		<-unblock
		return compaction.StructuredSummary{Goal: "obsolete"}, nil
	})
	var shutdown chan struct{}
	defer func() {
		close(unblock)
		if shutdown != nil {
			<-shutdown // join the fixture shutdown before its store cleanup
		}
	}()
	if err := s.agent.ScheduleCompactionContext(owned, owner.Conversation); err != nil {
		t.Fatal(err)
	}
	select {
	case <-entered:
	case <-time.After(2 * time.Second):
		t.Fatal("provider did not enter")
	}
	done := make(chan error, 1)
	shutdown = make(chan struct{})
	go func() { defer close(shutdown); done <- s.Shutdown() }()
	select {
	case <-canceled:
	case <-time.After(2 * time.Second):
		t.Fatal("shutdown did not cancel provider")
	}
	select {
	case err := <-done:
		if err != nil {
			t.Fatal(err)
		}
	case <-time.After(2 * time.Second):
		t.Fatal("shutdown waiting for canceled inference")
	}
}

// A foreground turn admitted before quit may finish during the drain. Its
// post-turn scheduling must not introduce a fresh debounce ticket.
func TestIntentionalQuitSkipsLateCompaction(t *testing.T) {
	s, _, owner := quitCompactionFixture(t, time.Hour, func(context.Context, []llm.Message) (compaction.StructuredSummary, error) {
		return compaction.StructuredSummary{}, context.Canceled
	})
	ctx, stop := context.WithTimeout(t.Context(), 10*time.Second)
	defer stop()
	client := attachQuitCompactionClient(t, ctx, s, owner)
	turn, ticket, err := s.BeginRetainedWork(ctx, owner, broker.ForegroundWork)
	if err != nil {
		t.Fatal(err)
	}
	defer ticket.Complete()
	// The release ack honestly reports a deferred durable commit; the quit
	// still succeeds and this test only cares about compaction admission.
	if err := client.ReleaseSession(ctx, s.coexistence.controlIdentity()); err != nil && !errors.Is(err, agentclient.ErrReleasePending) {
		t.Fatal(err)
	}
	if err := s.agent.ScheduleCompactionContext(turn, owner.Conversation); err != nil {
		t.Fatal(err)
	}
	if n := s.coexistence.admission.Snapshot(owner).Work[broker.CallbackWork]; n != 0 {
		t.Fatalf("admitted %d compactions after quit", n)
	}
}

func quitCompactionFixture(t *testing.T, delay time.Duration, summarize func(context.Context, []llm.Message) (compaction.StructuredSummary, error)) (*Server, context.Context, broker.Owner) {
	t.Helper()
	s, owned, owner, tasks := preparedWakeFixture(t, func(st conversation.Store) (*recap.Generator, *compactiongen.Generator) {
		g := compactiongen.New(st, summarize, compactor.Config{ActivationFloorTokens: 100, SegmentTokens: 1000, VerbatimRecent: 2}, contextmeter.Default(), delay)
		g.SetEnabled(true)
		return nil, g
	})
	// Shutdown must operate only on fixture resources, never a process signal
	// or a runtime outside this test.
	s.SetRuntimeManager(nil)
	s.SetShutdownControl(func(bool) *pb.ShutdownAgentResponse { return &pb.ShutdownAgentResponse{} })
	if err := tasks.HandleTaskNotification(owned, owner.Conversation, "one"); err != nil {
		t.Fatal(err)
	}
	seedQuitCompaction(t, s, owned, owner.Conversation)
	// Test deadlines, attachment lifetimes, and RPC cancellation must not be
	// able to satisfy the assertion about the compaction provider's context.
	return s, context.WithoutCancel(owned), owner
}

func seedQuitCompaction(t *testing.T, s *Server, ctx context.Context, id string) {
	t.Helper()
	st := s.persistSvc.Store()
	if err := st.EnsureConversation(ctx, id, "", "fixture"); err != nil {
		t.Fatal(err)
	}
	for i := 0; i < 12; i++ {
		turn := conversation.Turn{ID: fmt.Sprintf("%s-%d", id, i), ConversationID: id, Role: "user", Content: strings.Repeat("context evidence ", 500), CreatedAt: time.Unix(int64(100+i), 0)}
		if err := st.Append(ctx, turn); err != nil {
			t.Fatal(err)
		}
	}
}

func attachQuitCompactionClient(t *testing.T, ctx context.Context, s *Server, owner broker.Owner) *agentclient.Client {
	t.Helper()
	_, endpoint := serveCutoverFixture(t, s)
	id := s.coexistence.controlIdentity()
	client, err := agentclient.DialPinnedSession(ctx, agentclient.PinnedSessionIntent{
		Endpoint: endpoint, HostInstance: id.Host, Build: id.Build, Contract: id.Contract, SchemaVersion: id.Schema,
		ConversationID: owner.Conversation, OwnershipEpoch: owner.Epoch,
	})
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { _ = client.Close() })
	if _, err := client.AttachConversation(ctx, owner.Conversation); err != nil {
		t.Fatal("attach pinned terminal:", err)
	}
	return client
}

func resumeQuitCompaction(t *testing.T, source *Server, old broker.Owner) *Server {
	t.Helper()
	ctx, stop := context.WithTimeout(t.Context(), 2*time.Second)
	defer stop()
	// ReleaseSession can acknowledge asynchronous drain. Wait for the actual
	// release, not for the debounce interval or for producer shutdown.
	poll := time.NewTicker(5 * time.Millisecond)
	defer poll.Stop()
	for {
		row, err := conversation.ReadOwnership(ctx, source.coexistence.store, old.Conversation)
		if err == nil && row.State == "released" {
			break
		}
		select {
		case <-ctx.Done():
			t.Fatalf("intentional release left ownership blocked before fresh resume: %+v, %v (pending callbacks=%d)", row, err, source.coexistence.admission.Snapshot(old).Work[broker.CallbackWork])
		case <-poll.C:
		}
	}
	options := source.coexistence.options
	options.Host, options.Build = "B", "B"
	destination, err := NewCoexistenceServer(ctx, options)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() {
		for _, o := range destination.coexistence.owners {
			_ = o.Close()
		}
		_ = destination.coexistence.store.Close()
	})
	client, endpoint := serveCutoverFixture(t, destination)
	req := resumeRequest(destination, endpoint)
	req.Owner.Conversation = old.Conversation
	got, err := client.LifecycleResume(ctx, req)
	if err != nil || !got.GetReady() || got.GetOwner().GetHost() != "B" || got.GetOwner().GetEpoch() == "" || got.GetOwner().GetEpoch() == old.Epoch {
		t.Fatalf("fresh resume: %v, %v", got, err)
	}
	return destination
}
