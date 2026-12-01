package server

import (
	"context"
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
)

// Start at the same pinned-client release used by the CLI's intentional close,
// not at generator shutdown, transport disconnect, or a synthetic attachment.
func TestIntentionalQuitCancelsCompaction(t *testing.T) {
	t.Run("active-provider", func(t *testing.T) {
		type siblingKey struct{}
		entered := make(chan struct{})
		canceled := make(chan error, 1)
		allowReturn := make(chan struct{})
		siblingCtx := make(chan context.Context, 1)
		teardown := make(chan struct{})
		s, owned, owner := quitCompactionFixture(t, 0, func(run context.Context, _ []llm.Message) (compaction.StructuredSummary, error) {
			if run.Value(siblingKey{}) != nil {
				siblingCtx <- run
				<-teardown
				return compaction.StructuredSummary{}, context.Canceled
			}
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
			return compaction.StructuredSummary{}, run.Err()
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
		if err := s.agent.ScheduleCompactionContext(context.WithValue(seed, siblingKey{}, true), sibling.Conversation); err != nil {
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
		// Cancellation is not completion. The provider is still inside the call.
		row, err := conversation.ReadOwnership(ctx, s.coexistence.store, owner.Conversation)
		if err != nil || row.State != "owned" || row.Owner != owner.Host || row.Epoch != owner.Epoch {
			t.Fatalf("ownership changed before canceled provider returned: %+v, %v", row, err)
		}
		close(allowReturn)
		select {
		case err := <-closeRPC:
			if err != nil {
				t.Fatal("intentional release:", err)
			}
		case <-ctx.Done():
			t.Fatal("intentional release did not return:", ctx.Err())
		}
		resumeQuitCompaction(t, s, owner)
		if err := unrelated.Err(); err != nil {
			t.Fatalf("quit canceled unrelated conversation's active provider: %v", err)
		}
		row, err = conversation.ReadOwnership(ctx, s.coexistence.store, sibling.Conversation)
		if err != nil || row.State != "owned" || row.Owner != sibling.Host || row.Epoch != sibling.Epoch {
			t.Fatalf("quit affected unrelated ownership: %+v, %v", row, err)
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
	if err := client.ReleaseSession(ctx, s.coexistence.controlIdentity()); err != nil {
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

func resumeQuitCompaction(t *testing.T, source *Server, old broker.Owner) {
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
}
