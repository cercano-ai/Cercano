package server

import (
	"context"
	"errors"
	"fmt"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/compaction"
	"cercano/source/server/internal/compactiongen"
	"cercano/source/server/internal/compactor"
	"cercano/source/server/internal/contextmeter"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/recap"
	"cercano/source/server/pkg/config"
	pb "cercano/source/server/pkg/proto"
)

// Only the lost acknowledgement is injected. Reads, partial saves, ownership,
// scheduling, descendant completion, terminal drain and resume use real code.
type terminalCompactionStore struct {
	conversation.Store
	uncertain bool
	saves     int
	candidate conversation.Compaction
	canceled  bool
}

func (s *terminalCompactionStore) SaveCompaction(ctx context.Context, c conversation.Compaction) error {
	s.saves++
	s.candidate = c
	s.canceled = ctx.Err() != nil
	if s.uncertain {
		if err := s.Store.SaveCompaction(context.WithoutCancel(ctx), c); err != nil {
			return err
		}
		return context.Canceled
	}
	return s.Store.SaveCompaction(ctx, c)
}

func TestCompactionTerminalDrainResume(t *testing.T) {
	for _, mode := range []string{"inference-cancel", "provider-error", "partial-refusal", "partial-postcommit"} {
		t.Run(mode, func(t *testing.T) {
			ctx, stop := context.WithTimeout(t.Context(), 10*time.Second)
			defer stop()
			entered, finish := make(chan struct{}), make(chan struct{})
			var store *terminalCompactionStore
			var cancel context.CancelFunc
			calls := 0
			s, owned, owner, tasks := preparedWakeFixture(t, func(st conversation.Store) (*recap.Generator, *compactiongen.Generator) {
				store = &terminalCompactionStore{Store: st, uncertain: mode == "partial-postcommit"}
				g := compactiongen.New(store, func(run context.Context, _ []llm.Message) (compaction.StructuredSummary, error) {
					calls++
					if strings.HasPrefix(mode, "partial") && calls == 1 {
						return compaction.StructuredSummary{Goal: "partial progress"}, nil
					}
					close(entered)
					select {
					case <-finish:
					case <-ctx.Done():
						return compaction.StructuredSummary{}, ctx.Err()
					}
					if mode == "provider-error" {
						return compaction.StructuredSummary{}, errors.New("provider failed")
					}
					cancel()
					return compaction.StructuredSummary{}, run.Err()
				}, compactor.Config{ActivationFloorTokens: 100, SegmentTokens: 1000, VerbatimRecent: 2}, contextmeter.Default(), 0)
				g.SetEnabled(true)
				return nil, g
			})
			// Exclude the fixture's unrelated pending task notification.
			if err := tasks.HandleTaskNotification(owned, owner.Conversation, "one"); err != nil {
				t.Fatal(err)
			}
			finished := false
			defer func() {
				if !finished {
					close(finish)
				}
				s.preparedScheduling.close()
			}()
			scoped, complete, err := s.beginPreparedDispatch(owned, owner.Conversation, "compact-child")
			if err != nil {
				t.Fatal(err)
			}
			st := s.persistSvc.Store()
			if err := st.EnsureConversation(scoped, "compact-child", "", ""); err != nil {
				t.Fatal(err)
			}
			prior := conversation.Compaction{ConversationID: "compact-child", FrozenThrough: 1, ConsolidatedJSON: `{"goal":"prior"}`}
			if err := st.SaveCompaction(scoped, prior); err != nil {
				t.Fatal(err)
			}
			for i := 0; i < 12; i++ {
				if err := st.Append(scoped, conversation.Turn{ID: fmt.Sprint(i), ConversationID: "compact-child", Role: "user", Content: strings.Repeat("context evidence ", 500), CreatedAt: time.Unix(int64(100+i), 0)}); err != nil {
					t.Fatal(err)
				}
			}
			scheduled, c := context.WithCancel(scoped)
			cancel = c
			defer c()
			if err := s.agent.ScheduleCompactionContext(scheduled, "compact-child"); err != nil {
				t.Fatal(err)
			}
			select {
			case <-entered:
			case <-ctx.Done():
				t.Fatal("provider barrier", ctx.Err())
			}
			s.coexistence.options.ControlAuthorize = func(context.Context) error { return nil }
			attachment, err := s.coexistence.admission.AttachTerminal(owner, "terminal")
			if err != nil {
				t.Fatal(err)
			}
			defer attachment.Detach()
			if _, err := s.LifecycleRelease(foregroundBinding(reproLoopbackContext(), owner), &pb.LifecycleControlRequest{Target: s.coexistence.controlIdentity(), Source: s.coexistence.controlIdentity(), Owner: wireOwner(owner)}); err != nil {
				t.Fatal(err)
			}
			joined := make(chan error, 1)
			go func() { joined <- complete(nil) }()
			select {
			case err := <-joined:
				t.Fatalf("joined before provider exit: %v", err)
			case <-time.After(30 * time.Millisecond):
			}
			durable, err := conversation.ReadOwnership(ctx, s.coexistence.store, owner.Conversation)
			if err != nil || durable.State != "owned" || durable.Epoch != owner.Epoch {
				t.Fatalf("early release: %+v %v", durable, err)
			}
			close(finish)
			finished = true
			select {
			case err = <-joined:
			case <-ctx.Done():
				t.Fatal("join", ctx.Err())
			}
			uncertain := mode == "partial-postcommit"
			if (err != nil) != uncertain {
				t.Fatalf("join=%v uncertain=%v", err, uncertain)
			}
			saved, err := st.GetCompaction(ctx, "compact-child")
			if err != nil {
				t.Fatal(err)
			}
			if strings.HasPrefix(mode, "partial") {
				if calls != 2 || store.saves != 1 || !store.canceled || store.candidate.FrozenThrough <= prior.FrozenThrough {
					t.Fatalf("missing partial save: calls=%d store=%+v", calls, store)
				}
			} else if calls != 1 || store.saves != 0 {
				t.Fatal("inference-only path wrote")
			}
			if uncertain {
				if saved.FrozenThrough <= prior.FrozenThrough {
					t.Fatal("postcommit injection did not commit")
				}
			} else if saved.FrozenThrough != prior.FrozenThrough || saved.ConsolidatedJSON != prior.ConsolidatedJSON || saved.SegmentSummariesJSON != prior.SegmentSummariesJSON {
				t.Fatalf("prior changed: %+v", saved)
			}
			if !uncertain {
				for {
					durable, err = conversation.ReadOwnership(ctx, s.coexistence.store, owner.Conversation)
					if err != nil {
						t.Fatal(err)
					}
					if durable.State == "released" {
						break
					}
					select {
					case <-ctx.Done():
						t.Fatalf("drain did not release: %+v", durable)
					case <-time.After(time.Millisecond):
					}
				}
			}
			child, err := conversation.ReadOwnership(ctx, s.coexistence.store, "compact-child")
			if err != nil {
				t.Fatal(err)
			}
			if uncertain && child.State != "owned" || !uncertain && child.State != "released" {
				t.Fatalf("child=%+v", child)
			}
			_, sourceEndpoint := serveCutoverFixture(t, s)
			options := s.coexistence.options
			options.Host = "B"
			dir := t.TempDir()
			b, err := NewPreparedDurableServer(ctx, PreparedServerOptions{Coexistence: options, Config: config.Config{OpenRuntime: "synthetic"}, ConfigPath: filepath.Join(dir, "config"), RoutingPath: filepath.Join(dir, "routing"), FailurePath: filepath.Join(dir, "failures"), Agent: func(st conversation.Store) (*agent.Agent, error) {
				return agent.NewAgent(nil, nil, agent.WithPersistentStore(st)), nil
			}}, nil, nil, nil, nil)
			if err != nil {
				t.Fatal(err)
			}
			defer b.Shutdown()
			bc, endpoint := serveCutoverFixture(t, b)
			setResumeSource(b, s, sourceEndpoint)
			r := resumeRequest(b, endpoint)
			r.Owner.Conversation = owner.Conversation
			_, err = bc.LifecycleResume(ctx, r)
			if uncertain {
				if err == nil {
					t.Fatal("uncertain mutation transferred")
				}
				durable, e := conversation.ReadOwnership(ctx, s.coexistence.store, owner.Conversation)
				if e != nil || durable.State != "owned" || durable.Owner != owner.Host || durable.Epoch != owner.Epoch {
					t.Fatalf("uncertainty lost owner: %+v %v", durable, e)
				}
				if s.coexistence.admission.Snapshot(owner).UnresolvedWork == 0 {
					t.Fatal("uncertainty fence lost")
				}
			} else {
				if err != nil {
					t.Fatal(err)
				}
				fresh := ownerOf(b.coexistence.owners[owner.Conversation])
				if fresh.Host != "B" || fresh.Epoch == owner.Epoch {
					t.Fatalf("not fresh: %+v", fresh)
				}
				if err := st.EnsureConversation(owned, owner.Conversation, "", ""); err == nil {
					t.Fatal("stale owner still writes")
				}
			}
		})
	}
}
