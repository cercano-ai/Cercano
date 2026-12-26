package server

import (
	"context"
	"errors"
	"io"
	"path/filepath"
	"slices"
	"testing"
	"time"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/compaction"
	"cercano/source/server/internal/compactiongen"
	"cercano/source/server/internal/compactor"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/recap"
	"cercano/source/server/internal/runner"
	pb "cercano/source/server/pkg/proto"
	"google.golang.org/grpc/metadata"
)

// A reply save that passed the turn fence before its turn was replaced is still
// required. It must land before anything the replacement turn writes, be visible
// to the replacement's history, and leave nothing that blocks terminal release.
func TestForegroundDelayedReplyPrecedesSuccessor(t *testing.T) {
	const input1, reply1, input2, reply2 = "question one", "reply one", "question two", "reply two"
	for _, clientCanceled := range []bool{false, true} {
		t.Run(map[bool]string{false: "superseded", true: "client-canceled-then-replaced"}[clientCanceled], func(t *testing.T) {
			for _, key := range []string{"HOME", "XDG_CONFIG_HOME", "XDG_DATA_HOME"} {
				t.Setenv(key, t.TempDir())
			}
			h := newPhase1CloseHarness(t)
			sqlite := h.a.coexistence.store.(foregroundInputSQLite)
			replyHeld, input2Saved := make(chan struct{}), make(chan struct{})
			gate, releaseReply := phase1Barrier()
			store := foregroundInputAckStore{foregroundInputSQLite: sqlite, appendInput: func(ctx context.Context, turn conversation.Turn) conversation.StorageResult {
				if turn.Content == reply1 {
					close(replyHeld)
					<-gate
				}
				r := sqlite.AppendResult(ctx, turn)
				if turn.Content == input2 {
					close(input2Saved)
				}
				return r
			}}
			dir := t.TempDir()
			ag := agent.NewAgent(nil, nil, agent.WithPersistentStore(store))
			s := NewServerWithLogs(ag, nil, nil, nil, nil, filepath.Join(dir, "routing"), filepath.Join(dir, "failures"))
			s.coexistence = h.a.coexistence
			h.a = s
			t.Cleanup(func() { _ = s.Shutdown() })
			s.installPreparedScheduling(ag, func(st conversation.Store) (*recap.Generator, *compactiongen.Generator) {
				// As in production, the debounce outlasts the turn. Zero would race
				// optional background saves against turn cancellation, which can
				// block release even without overlapping turns.
				const debounce = time.Hour
				summarize := func(context.Context, []llm.Message) (compaction.StructuredSummary, error) {
					return compaction.StructuredSummary{Goal: "fixture"}, nil
				}
				c := compactiongen.New(st, summarize, compactor.Config{}, regenerationTestTokenizer{}, debounce)
				c.SetEnabled(true)
				return recap.New(st, func(context.Context, string) (string, error) { return "recap", nil }, debounce, 10), c
			})
			cleanup := make(chan struct{})
			s.coexistence.options.Cleanup = func(context.Context, broker.Owner) error { close(cleanup); return nil }
			s.SetCloudLLMProvider(&scriptedProvider{})
			s.SetToolRegistry(agenttools.NewRegistry())

			type run struct {
				ctx  context.Context
				work *foregroundWork
				gen  uint64
			}
			firstRun, secondRun := make(chan run, 1), make(chan run, 1)
			historyAtSuccessor := make(chan []conversation.Turn, 1)
			s.inProcessRunner = foregroundInputRunner(func(ctx context.Context, req runner.Request, persist runner.PersistFunc) (runner.Result, error) {
				r := run{ctx, ctx.Value(foregroundKey{}).(*foregroundWork), req.Gen}
				reply := reply1
				if req.Input == input2 {
					reply = reply2
					// The real runner assembles history here, before saving its input.
					turns, err := sqlite.GetTurns(h.ctx, h.old.Conversation)
					if err != nil {
						t.Error(err)
					}
					historyAtSuccessor <- turns
					secondRun <- r
				} else {
					firstRun <- r
				}
				persist(llm.Message{Role: llm.RoleUser, Blocks: agent.UserMessage(req.Input, nil).Blocks})
				persist(llm.Message{Role: llm.RoleAssistant, Blocks: []llm.Block{{Type: llm.BlockText, Text: reply}}})
				return runner.Result{FinalText: reply, Model: "synthetic"}, ctx.Err()
			})
			h.serve(t)
			conn, joinHandlers := deliveryLossConn(t, s)
			// Registered last so a failed test unblocks the append before servers stop.
			t.Cleanup(releaseReply)
			send := func(ctx context.Context, input string) <-chan struct{} {
				t.Helper()
				md, _ := metadata.FromIncomingContext(foregroundBinding(ctx, h.old))
				stream, err := pb.NewAgentClient(conn).StreamProcessRequest(metadata.NewOutgoingContext(ctx, md), &pb.ProcessRequestRequest{ConversationId: h.old.Conversation, Input: input})
				if err != nil {
					t.Fatal(err)
				}
				done := make(chan struct{})
				go func() {
					defer close(done)
					for err == nil {
						_, err = stream.Recv()
					}
				}()
				return done
			}

			ctx1, cancel1 := context.WithCancel(h.ctx)
			defer cancel1()
			done1 := send(ctx1, input1)
			phase1Wait(t, h.ctx, replyHeld, "first reply save admitted")
			first := <-firstRun
			if clientCanceled {
				cancel1()
				phase1Wait(t, h.ctx, first.ctx.Done(), "client cancellation")
			}
			done2 := send(h.ctx, input2)
			phase1Wait(t, h.ctx, first.ctx.Done(), "first turn canceled")
			for s.turnIsCurrent(h.old.Conversation, first.gen) {
				select {
				case <-h.ctx.Done():
					t.Fatal("successor never replaced the first turn")
				case <-time.After(time.Millisecond):
				}
			}
			// The successor now owns the conversation. Give it room to overtake
			// the held reply; the window can only expose a bug, not cause a failure.
			select {
			case <-input2Saved:
				t.Error("successor input was saved while the earlier reply save was pending")
			case <-time.After(200 * time.Millisecond):
			}
			releaseReply()
			phase1Wait(t, h.ctx, done1, "first turn joined")
			phase1Wait(t, h.ctx, done2, "successor joined")
			joinHandlers()

			if turns := <-historyAtSuccessor; len(turns) != 2 || turns[1].Content != reply1 {
				t.Errorf("successor history is missing the earlier reply: %+v", turns)
			}
			// Read through the destination's independent SQLite connection.
			turns, err := h.b.coexistence.store.GetTurns(h.ctx, h.old.Conversation)
			if err != nil {
				t.Fatal(err)
			}
			var got []string
			for _, turn := range turns {
				got = append(got, turn.Content)
			}
			want := []string{input1, reply1, input2, reply2}
			if len(got) != len(want) {
				t.Fatalf("durable turns = %q, want %q", got, want)
			}
			for i := range want {
				if got[i] != want[i] {
					t.Errorf("durable order = %q, want %q", got, want)
					break
				}
			}
			for name, w := range map[string]*foregroundWork{"first": first.work, "successor": (<-secondRun).work} {
				if d := w.ticket.Diagnostic(); !d.Scope.Sealed || d.Unresolved || d.Scope.RequiredWritesPending != 0 || d.Scope.UnknownWrites != 0 || d.Scope.PendingHandoffs != 0 {
					t.Errorf("%s scope did not settle: %+v", name, d)
				}
			}
			h.closeTerminal(t)
			phase1Wait(t, h.ctx, cleanup, "terminal release")
			s.coexistence.mu.Lock()
			s.coexistence.mu.Unlock()
			h.durable(t, "released", h.old.Host, h.old.Epoch)
			h.resume(t, false)
		})
	}
}

type overlapEnsurer interface {
	EnsureConversationResult(context.Context, string, string, string) conversation.StorageResult
}

// overlapAgentStore keeps SQLite's commit evidence for the agent's ensure.
type overlapAgentStore struct {
	foregroundInputAckStore
	overlapEnsurer
}

// overlapRouter sends every request to one provider, without a tool loop.
type overlapRouter struct {
	process func(context.Context, *agent.Request) (*agent.Response, error)
}

func (r overlapRouter) SelectProvider(*agent.Request, agent.Intent) (agent.TurnRunner, error) {
	return r, nil
}
func (overlapRouter) ClassifyIntent(*agent.Request) (agent.Intent, error) {
	return agent.IntentChat, nil
}
func (r overlapRouter) Tiers() agent.Tiers { return agent.Tiers{Open: r} }
func (overlapRouter) Name() string         { return "synthetic" }
func (r overlapRouter) Process(ctx context.Context, req *agent.Request) (*agent.Response, error) {
	return r.process(ctx, req)
}

// Without a tool loop the agent saves the input before the provider runs and the
// reply after it returns. Each save needs the same fence: once admitted it lands
// before the replacement turn, and a stale reply is not written at all.
func TestForegroundAgentDelayedTurnPrecedesSuccessor(t *testing.T) {
	const input1, reply1, input2, reply2 = "question one", "reply one", "question two", "reply two"
	for _, tc := range []struct {
		name           string
		holdAt         string // save to hold; empty holds the provider instead
		clientCanceled bool
	}{
		{name: "superseded-at-input", holdAt: input1},
		{name: "superseded-at-reply", holdAt: reply1},
		{name: "client-canceled-then-replaced", holdAt: reply1, clientCanceled: true},
		{name: "provider-returns-after-replacement"},
	} {
		for _, unary := range []bool{false, true} {
			t.Run(tc.name+map[bool]string{false: "/stream", true: "/unary"}[unary], func(t *testing.T) {
				for _, key := range []string{"HOME", "XDG_CONFIG_HOME", "XDG_DATA_HOME"} {
					t.Setenv(key, t.TempDir())
				}
				h := newPhase1CloseHarness(t)
				sqlite := h.a.coexistence.store.(foregroundInputSQLite)
				held, input2Saved := make(chan struct{}), make(chan struct{})
				gate, release := phase1Barrier()
				ensurer := sqlite.(overlapEnsurer)
				store := overlapAgentStore{overlapEnsurer: ensurer, foregroundInputAckStore: foregroundInputAckStore{foregroundInputSQLite: sqlite, appendInput: func(ctx context.Context, turn conversation.Turn) conversation.StorageResult {
					if turn.Content == tc.holdAt {
						close(held)
						<-gate
					}
					r := sqlite.AppendResult(ctx, turn)
					if turn.Content == input2 {
						close(input2Saved)
					}
					return r
				}}}
				firstCtx, secondCtx := make(chan context.Context, 1), make(chan context.Context, 1)
				historyAtSuccessor := make(chan []conversation.Turn, 1)
				provider := overlapRouter{func(ctx context.Context, req *agent.Request) (*agent.Response, error) {
					if req.Input == input2 {
						turns, err := sqlite.GetTurns(h.ctx, h.old.Conversation)
						if err != nil {
							t.Error(err)
						}
						historyAtSuccessor <- turns
						secondCtx <- ctx
						return &agent.Response{Output: reply2}, nil
					}
					firstCtx <- ctx
					if tc.holdAt == "" {
						close(held)
						<-gate // A provider may finish despite cancellation.
					}
					return &agent.Response{Output: reply1}, nil
				}}
				dir := t.TempDir()
				ag := agent.NewAgent(provider, nil, agent.WithPersistentStore(store))
				s := NewServerWithLogs(ag, nil, nil, nil, nil, filepath.Join(dir, "routing"), filepath.Join(dir, "failures"))
				s.coexistence = h.a.coexistence
				h.a = s
				t.Cleanup(func() { _ = s.Shutdown() })
				cleanup := make(chan struct{})
				s.coexistence.options.Cleanup = func(context.Context, broker.Owner) error { close(cleanup); return nil }
				h.serve(t)
				conn, joinHandlers := deliveryLossConn(t, s)
				// Registered last so a failed test unblocks the turn before servers stop.
				t.Cleanup(release)
				send := func(ctx context.Context, input string) <-chan error {
					md, _ := metadata.FromIncomingContext(foregroundBinding(ctx, h.old))
					ctx = metadata.NewOutgoingContext(ctx, md)
					req := &pb.ProcessRequestRequest{ConversationId: h.old.Conversation, Input: input}
					done := make(chan error, 1)
					go func() {
						client := pb.NewAgentClient(conn)
						if unary {
							_, err := client.ProcessRequest(ctx, req)
							done <- err
							return
						}
						stream, err := client.StreamProcessRequest(ctx, req)
						for err == nil {
							_, err = stream.Recv()
						}
						if errors.Is(err, io.EOF) {
							err = nil
						}
						done <- err
					}()
					return done
				}
				join := func(done <-chan error, name string) error {
					t.Helper()
					select {
					case err := <-done:
						return err
					case <-h.ctx.Done():
						t.Fatalf("%s did not finish", name)
						return nil
					}
				}

				ctx1, cancel1 := context.WithCancel(h.ctx)
				defer cancel1()
				done1 := send(ctx1, input1)
				phase1Wait(t, h.ctx, held, "first turn held")
				var first context.Context
				if tc.holdAt != input1 { // A held input has not reached the provider.
					first = <-firstCtx
				}
				if tc.clientCanceled {
					cancel1()
					phase1Wait(t, h.ctx, first.Done(), "client cancellation")
				}
				done2 := send(h.ctx, input2)
				if first != nil {
					phase1Wait(t, h.ctx, first.Done(), "first turn canceled")
				}
				var err2 error
				if tc.holdAt == "" {
					err2 = join(done2, "successor") // Nothing is admitted, so nothing blocks it.
					release()
				} else {
					// The window can only expose a bug, not cause a failure.
					select {
					case <-input2Saved:
						t.Error("successor input was saved while the earlier turn save was pending")
					case <-time.After(200 * time.Millisecond):
					}
					release()
					err2 = join(done2, "successor")
				}
				if first == nil {
					first = <-firstCtx
				}
				if err2 != nil {
					t.Errorf("successor failed: %v", err2)
				}
				_ = join(done1, "first turn")
				joinHandlers()

				want := []string{input1, input2, reply2}
				if tc.holdAt == reply1 {
					want = []string{input1, reply1, input2, reply2}
				}
				contents := func(turns []conversation.Turn) []string {
					out := []string{}
					for _, turn := range turns {
						out = append(out, turn.Content)
					}
					return out
				}
				if got := contents(<-historyAtSuccessor); !slices.Equal(got, want[:len(want)-1]) {
					t.Errorf("history at successor = %q, want %q", got, want[:len(want)-1])
				}
				// Read through the destination's independent SQLite connection.
				turns, err := h.b.coexistence.store.GetTurns(h.ctx, h.old.Conversation)
				if err != nil {
					t.Fatal(err)
				}
				if got := contents(turns); !slices.Equal(got, want) {
					t.Errorf("durable order = %q, want %q", got, want)
				}
				for name, ctx := range map[string]context.Context{"first": first, "successor": <-secondCtx} {
					d := ctx.Value(foregroundKey{}).(*foregroundWork).ticket.Diagnostic()
					if !d.Scope.Sealed || d.Unresolved || d.Scope.RequiredWritesPending != 0 || d.Scope.UnknownWrites != 0 || d.Scope.PendingHandoffs != 0 {
						t.Errorf("%s scope did not settle: %+v", name, d)
					}
				}
				h.closeTerminal(t)
				phase1Wait(t, h.ctx, cleanup, "terminal release")
			})
		}
	}
}
