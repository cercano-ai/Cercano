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
)

// Reads are deterministic fixtures; every auxiliary mutation is intercepted.
// Ownership admission, scheduling, completion and descendant release are real.
type auxiliaryJoinStore struct {
	conversation.Store
	mutations atomic.Int32
}

func (s *auxiliaryJoinStore) Get(context.Context, string) (conversation.Info, error) {
	return conversation.Info{}, nil
}
func (s *auxiliaryJoinStore) GetTurns(context.Context, string) ([]conversation.Turn, error) {
	var turns []conversation.Turn
	for i := 0; i < 12; i++ {
		turns = append(turns, conversation.Turn{ID: fmt.Sprint(i), Role: "user", Content: strings.Repeat("lorem ipsum dolor sit amet ", 201), CreatedAt: time.Unix(int64(100+i), 0)})
	}
	return turns, nil
}
func (s *auxiliaryJoinStore) GetCompaction(context.Context, string) (conversation.Compaction, error) {
	return conversation.Compaction{}, nil
}
func (s *auxiliaryJoinStore) SaveCompaction(context.Context, conversation.Compaction) error {
	s.mutations.Add(1)
	return errors.New("unexpected save")
}
func (s *auxiliaryJoinStore) UpdateRecap(context.Context, string, string) error {
	s.mutations.Add(1)
	return errors.New("unexpected recap write")
}
func (s *auxiliaryJoinStore) SetGeneratedTitle(context.Context, string, string) error {
	s.mutations.Add(1)
	return errors.New("unexpected title write")
}

func TestPreparedAuxiliaryJoinOutcome(t *testing.T) {
	for _, producer := range []string{"compaction", "recap"} {
		for _, outcome := range []string{"cancel-inference", "provider-error", "cancel-pending"} {
			t.Run(producer+"/"+outcome, func(t *testing.T) {
				entered, finish, returned := make(chan struct{}), make(chan struct{}), make(chan struct{})
				var store *auxiliaryJoinStore
				var callbacks atomic.Int32
				provider := func(ctx context.Context) error {
					close(entered)
					<-finish
					defer close(returned)
					if outcome == "cancel-inference" {
						return ctx.Err()
					}
					return errors.New("ordinary provider failure")
				}
				s, ctx, owner, _ := preparedWakeFixture(t, func(st conversation.Store) (*recap.Generator, *compactiongen.Generator) {
					store = &auxiliaryJoinStore{Store: st}
					delay := time.Duration(0)
					if outcome == "cancel-pending" {
						delay = time.Hour
					}
					if producer == "recap" {
						return recap.New(store, func(ctx context.Context, _ string) (string, error) { return "", provider(ctx) }, delay, 10), nil
					}
					c := compactiongen.New(store, func(ctx context.Context, _ []llm.Message) (compaction.StructuredSummary, error) {
						return compaction.StructuredSummary{}, provider(ctx)
					}, compactor.Config{ActivationFloorTokens: 1000, SegmentTokens: 4000, VerbatimRecent: 2}, contextmeter.Default(), delay)
					c.SetEnabled(true)
					c.SetContextUsageFn(func(context.Context, string, int, int) { callbacks.Add(1) })
					return nil, c
				})
				released := false
				defer func() {
					if !released {
						close(finish)
					}
					s.preparedScheduling.close()
					if cap := s.coexistence.owners["aux-child"]; cap != nil {
						_ = cap.Close()
					}
				}()
				scoped, complete, err := s.beginPreparedDispatch(ctx, owner.Conversation, "aux-child")
				if err != nil {
					t.Fatal(err)
				}
				scheduled, cancel := context.WithCancel(scoped)
				defer cancel()
				if producer == "recap" {
					err = s.agent.ScheduleRecapContext(scheduled, "aux-child")
				} else {
					err = s.agent.ScheduleCompactionContext(scheduled, "aux-child")
				}
				if err != nil {
					t.Fatal(err)
				}
				if outcome != "cancel-pending" {
					select {
					case <-entered:
					case <-time.After(5 * time.Second):
						t.Fatal("provider not entered")
					}
				}
				if outcome != "provider-error" {
					cancel()
				}
				joined := make(chan error, 1)
				go func() { joined <- complete(nil) }()
				if outcome != "cancel-pending" {
					select {
					case err := <-joined:
						t.Fatalf("joined before provider returned: %v", err)
					case <-time.After(30 * time.Millisecond):
					}
					if err := s.ReleaseRetained(ctx, owner, nil); !errors.Is(err, broker.ErrAdmissionBusy) {
						t.Fatalf("unjoined provider not retained: %v", err)
					}
				}
				close(finish)
				released = true
				if outcome != "cancel-pending" {
					<-returned
				}
				select {
				case err := <-joined:
					if err != nil {
						t.Errorf("safe auxiliary outcome blocked descendant join: %v", err)
					}
				case <-time.After(5 * time.Second):
					t.Fatal("join hung")
				}
				if store.mutations.Load() != 0 || callbacks.Load() != 0 {
					t.Fatalf("false-blocker fixture attempted mutation: writes=%d callbacks=%d", store.mutations.Load(), callbacks.Load())
				}
				state, err := conversation.ReadOwnership(ctx, s.coexistence.store, "aux-child")
				if err != nil || state.State != "released" {
					t.Errorf("child not released: %+v %v", state, err)
				}
				if err := s.ReleaseRetained(ctx, owner, nil); err != nil {
					t.Errorf("parent blocked: %v", err)
				}
			})
		}
	}
}

// Deadline is consulted by WithExecutionBudget after the owned scheduler's
// fence check and before runCompaction registers its execution. This barrier
// exercises that race without a production test hook or timing dependency.
type registrationBarrierContext struct {
	context.Context
	entered, resume chan struct{}
	once            atomic.Bool
}

func (c *registrationBarrierContext) Deadline() (time.Time, bool) {
	if c.once.CompareAndSwap(false, true) {
		close(c.entered)
		<-c.resume
	}
	return c.Context.Deadline()
}

func TestPreparedCompactionRegistrationRefusalRace(t *testing.T) {
	var store *auxiliaryJoinStore
	var generator *compactiongen.Generator
	var calls, callbacks atomic.Int32
	s, ctx, owner, _ := preparedWakeFixture(t, func(st conversation.Store) (*recap.Generator, *compactiongen.Generator) {
		store = &auxiliaryJoinStore{Store: st}
		generator = compactiongen.New(store, func(context.Context, []llm.Message) (compaction.StructuredSummary, error) {
			calls.Add(1)
			return compaction.StructuredSummary{}, errors.New("unexpected inference")
		}, compactor.Config{}, contextmeter.Default(), 0)
		generator.SetEnabled(true)
		generator.SetContextUsageFn(func(context.Context, string, int, int) { callbacks.Add(1) })
		return nil, generator
	})
	scoped, complete, err := s.beginPreparedDispatch(ctx, owner.Conversation, "refused-child")
	if err != nil {
		t.Fatal(err)
	}
	barrier := &registrationBarrierContext{Context: scoped, entered: make(chan struct{}), resume: make(chan struct{})}
	resumed := false
	defer func() {
		if !resumed {
			close(barrier.resume)
		}
		s.preparedScheduling.close()
	}()
	if err := s.agent.ScheduleCompactionContext(barrier, "refused-child"); err != nil {
		t.Fatal(err)
	}
	select {
	case <-barrier.entered:
	case <-time.After(5 * time.Second):
		t.Fatal("registration boundary not reached")
	}
	joined := make(chan error, 1)
	go func() { joined <- complete(nil) }()
	select {
	case err := <-joined:
		t.Fatalf("released before registration returned: %v", err)
	case <-time.After(30 * time.Millisecond):
	}
	if err := s.ReleaseRetained(ctx, owner, nil); !errors.Is(err, broker.ErrAdmissionBusy) {
		t.Fatalf("unjoined work lost: %v", err)
	}
	generator.Fence()
	close(barrier.resume)
	resumed = true
	select {
	case err := <-joined:
		if err != nil {
			t.Fatal(err)
		}
	case <-time.After(5 * time.Second):
		t.Fatal("join hung")
	}
	if calls.Load() != 0 || callbacks.Load() != 0 || store.mutations.Load() != 0 {
		t.Fatal("refused execution had effects")
	}
	state, err := conversation.ReadOwnership(ctx, s.coexistence.store, "refused-child")
	if err != nil || state.State != "released" {
		t.Fatalf("child ownership=%+v err=%v", state, err)
	}
	if err := s.ReleaseRetained(ctx, owner, nil); err != nil {
		t.Fatal(err)
	}
}
