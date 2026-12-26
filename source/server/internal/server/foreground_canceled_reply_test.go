package server

import (
	"context"
	"errors"
	"path/filepath"
	"sync"
	"sync/atomic"
	"testing"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/compactiongen"
	"cercano/source/server/internal/compactor"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/recap"
	"cercano/source/server/internal/runner"
	pb "cercano/source/server/pkg/proto"
	"google.golang.org/grpc/metadata"
)

// preflightContext reports when SQLite's append has made its cancellation
// preflight, so a test can cancel between that check and writer admission.
type preflightContext struct {
	context.Context
	once  *sync.Once
	after func()
}

func (c preflightContext) Err() error {
	err := c.Context.Err()
	c.once.Do(c.after)
	return err
}

// A completed assistant reply is a required save. Client cancellation racing its
// append must neither lose the reply nor leave a pending write with no producer
// left to retry it, which blocks terminal release forever.
func TestForegroundCanceledReplyReleases(t *testing.T) {
	const input, reply = "question", "completed reply"
	for _, tc := range []struct {
		name          string
		beforeAppend  bool // cancel before the append rather than after its preflight
		lost, refused bool
	}{
		{name: "canceled-after-preflight"},
		{name: "canceled-before-append", beforeAppend: true},
		{name: "canceled-with-lost-ack", lost: true},
		{name: "canceled-with-refused-save", refused: true},
	} {
		t.Run(tc.name, func(t *testing.T) {
			for _, key := range []string{"HOME", "XDG_CONFIG_HOME", "XDG_DATA_HOME"} {
				t.Setenv(key, t.TempDir())
			}
			h := newPhase1CloseHarness(t)
			sqlite := h.a.coexistence.store.(foregroundInputSQLite)
			var cancelTurn func()
			var replies atomic.Int32
			store := foregroundInputAckStore{foregroundInputSQLite: sqlite, appendInput: func(ctx context.Context, turn conversation.Turn) conversation.StorageResult {
				if turn.Role != "assistant" {
					return sqlite.AppendResult(ctx, turn)
				}
				replies.Add(1)
				if tc.refused {
					cancelTurn()
					return conversation.NewStorageResult(conversation.OutcomeNotEntered, errors.New("fixture writer unavailable"))
				}
				r := sqlite.AppendResult(preflightContext{Context: ctx, once: new(sync.Once), after: cancelTurn}, turn)
				if tc.lost && r.Evidence() == conversation.OutcomeCommitted {
					return conversation.NewStorageResult(conversation.OutcomeUnknown, errors.New("fixture lost acknowledgement"))
				}
				return r
			}}
			dir := t.TempDir()
			ag := agent.NewAgent(nil, nil, agent.WithPersistentStore(store))
			s := NewServerWithLogs(ag, nil, nil, nil, nil, filepath.Join(dir, "routing"), filepath.Join(dir, "failures"))
			s.coexistence = h.a.coexistence
			h.a = s
			t.Cleanup(func() { _ = s.Shutdown() })
			// Include the real post-append handoffs: they must settle too.
			s.installPreparedScheduling(ag, func(st conversation.Store) (*recap.Generator, *compactiongen.Generator) {
				c := compactiongen.New(st, nil, compactor.Config{}, regenerationTestTokenizer{}, 0)
				c.SetEnabled(true)
				return recap.New(st, func(context.Context, string) (string, error) { return "recap", nil }, 0, 10), c
			})
			cleanup := make(chan struct{})
			s.coexistence.options.Cleanup = func(context.Context, broker.Owner) error { close(cleanup); return nil }
			s.SetCloudLLMProvider(&scriptedProvider{})
			s.SetToolRegistry(agenttools.NewRegistry())

			ctx, cancel := context.WithCancel(h.ctx)
			defer cancel()
			work := make(chan *foregroundWork, 1)
			s.inProcessRunner = foregroundInputRunner(func(runCtx context.Context, req runner.Request, persist runner.PersistFunc) (runner.Result, error) {
				work <- runCtx.Value(foregroundKey{}).(*foregroundWork)
				cancelTurn = func() {
					cancel()
					phase1Wait(t, h.ctx, runCtx.Done(), "server observed client cancellation")
				}
				persist(llm.Message{Role: llm.RoleUser, Blocks: agent.UserMessage(req.Input, nil).Blocks})
				if tc.beforeAppend {
					cancelTurn()
				}
				persist(llm.Message{Role: llm.RoleAssistant, Blocks: []llm.Block{{Type: llm.BlockText, Text: reply}}})
				return runner.Result{}, runCtx.Err()
			})
			h.serve(t)
			conn, joinHandler := deliveryLossConn(t, s)
			md, _ := metadata.FromIncomingContext(foregroundBinding(ctx, h.old))
			stream, err := pb.NewAgentClient(conn).StreamProcessRequest(metadata.NewOutgoingContext(ctx, md), &pb.ProcessRequestRequest{ConversationId: h.old.Conversation, Input: input})
			if err != nil {
				t.Fatal(err)
			}
			var w *foregroundWork
			select {
			case w = <-work:
			case <-h.ctx.Done():
				t.Fatal("runner did not start")
			}
			for err == nil {
				_, err = stream.Recv()
			}
			joinHandler()

			turns, err := h.b.coexistence.store.GetTurns(h.ctx, h.old.Conversation)
			if err != nil {
				t.Fatal(err)
			}
			want := 2
			if tc.refused {
				want = 1
			}
			if len(turns) != want || turns[0].Content != input || (want == 2 && (turns[1].Role != "assistant" || turns[1].Content != reply)) {
				t.Errorf("durable turns: %+v", turns)
			}
			d := w.ticket.Diagnostic()
			wantPending, wantUnknown := 0, 0
			if tc.refused {
				wantPending = 1
			}
			if tc.lost {
				wantUnknown = 1
			}
			if !d.Scope.Sealed || d.Scope.RequiredWritesPending != wantPending || d.Scope.UnknownWrites != wantUnknown || d.Scope.PendingHandoffs != 0 || replies.Load() != 1 {
				t.Errorf("sealed scope: %+v, first failure %+v, reply appends %d", d.Scope, d.FirstFailure, replies.Load())
			}
			h.closeTerminal(t)
			if tc.lost || tc.refused {
				h.resume(t, true)
				return
			}
			if t.Failed() {
				h.resume(t, true) // Confirm the durable release is blocked.
				return
			}
			phase1Wait(t, h.ctx, cleanup, "terminal release")
			s.coexistence.mu.Lock()
			s.coexistence.mu.Unlock()
			h.durable(t, "released", h.old.Host, h.old.Epoch)
			h.resume(t, false)
		})
	}
}
