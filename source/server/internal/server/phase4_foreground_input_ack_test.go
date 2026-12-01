package server

import (
	"context"
	"errors"
	"path/filepath"
	"sync/atomic"
	"testing"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/runner"
	pb "cercano/source/server/pkg/proto"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/metadata"
	"google.golang.org/grpc/status"
)

type foregroundInputSQLite interface {
	conversation.Store
	AppendResult(context.Context, conversation.Turn) conversation.StorageResult
}

type foregroundInputAckStore struct {
	foregroundInputSQLite
	appendInput func(context.Context, conversation.Turn) conversation.StorageResult
}

func (s foregroundInputAckStore) AppendResult(ctx context.Context, turn conversation.Turn) conversation.StorageResult {
	return s.appendInput(ctx, turn)
}

type foregroundInputRunner func(context.Context, runner.Request, runner.PersistFunc) (runner.Result, error)

func (f foregroundInputRunner) RunTurn(ctx context.Context, req runner.Request, _ runner.EventSink, _ runner.PermissionRequester, persist runner.PersistFunc) (runner.Result, error) {
	return f(ctx, req, persist)
}

func TestPhase4ForegroundInputAppendAcknowledgement(t *testing.T) {
	const input = "one foreground input"
	for _, tc := range []struct {
		name string
		lost bool
	}{
		{name: "canceled-before-sqlite-write"},
		{name: "sqlite-committed-ack-lost", lost: true},
	} {
		t.Run(tc.name, func(t *testing.T) {
			t.Setenv("HOME", t.TempDir())
			t.Setenv("XDG_CONFIG_HOME", t.TempDir())
			t.Setenv("XDG_DATA_HOME", t.TempDir())
			h := newPhase1CloseHarness(t)
			sqlite := h.a.coexistence.store.(foregroundInputSQLite)
			atBoundary := make(chan context.Context, 1)
			gate, proceed := phase1Barrier()
			var entered, runs atomic.Int32
			store := foregroundInputAckStore{foregroundInputSQLite: sqlite, appendInput: func(ctx context.Context, turn conversation.Turn) conversation.StorageResult {
				if entered.Add(1) != 1 || turn.Role != "user" || turn.ConversationID != h.old.Conversation || turn.Content != input {
					t.Errorf("unexpected foreground append: %+v", turn)
					return conversation.NewStorageResult(conversation.OutcomeUnknown, errors.New("unexpected append"))
				}
				if tc.lost {
					r := sqlite.AppendResult(ctx, turn)
					if r.Evidence() != conversation.OutcomeCommitted || r.Err != nil {
						t.Errorf("SQLite did not commit before ack injection: %+v", r)
						return r
					}
					atBoundary <- ctx
					<-gate
					return conversation.NewStorageResult(conversation.OutcomeUnknown, errors.New("injected loss of user append acknowledgement"))
				}
				atBoundary <- ctx
				<-gate
				r := sqlite.AppendResult(ctx, turn)
				if _, ok := r.Err.(*conversation.TurnWriteRefused); !ok || r.Evidence() != conversation.OutcomeNotEntered || !errors.Is(r.Err, context.Canceled) {
					t.Errorf("expected SQLite preflight refusal, got %+v", r)
				}
				return r
			}}
			dir := t.TempDir()
			s := NewServerWithLogs(agent.NewAgent(nil, nil, agent.WithPersistentStore(store)), nil, nil, nil, nil, filepath.Join(dir, "routing"), filepath.Join(dir, "failures"))
			s.coexistence = h.a.coexistence
			h.a = s
			t.Cleanup(func() { _ = s.Shutdown() })
			cleanup := make(chan struct{})
			s.coexistence.options.Cleanup = func(_ context.Context, owner broker.Owner) error {
				if owner != h.old || tc.lost {
					t.Errorf("unexpected source teardown: %+v", owner)
				}
				close(cleanup)
				return nil
			}
			s.SetCloudLLMProvider(&scriptedProvider{})
			s.SetToolRegistry(agenttools.NewRegistry())
			// Drive only the production host's user persistence callback. No
			// model, assistant append, or request accounting can mask its result.
			s.inProcessRunner = foregroundInputRunner(func(ctx context.Context, req runner.Request, persist runner.PersistFunc) (runner.Result, error) {
				runs.Add(1)
				persist(llm.Message{Role: llm.Role(req.InputRole), Blocks: agent.UserMessage(req.Input, req.Images).Blocks})
				if err := ctx.Err(); err != nil {
					return runner.Result{}, err
				}
				return runner.Result{FinalText: "synthetic completion", Model: "synthetic"}, nil
			})
			h.serve(t)
			conn, joinHandler := deliveryLossConn(t, s)
			defer proceed()
			ctx, cancel := context.WithCancel(h.ctx)
			defer cancel()
			md, _ := metadata.FromIncomingContext(foregroundBinding(ctx, h.old))
			stream, err := pb.NewAgentClient(conn).StreamProcessRequest(metadata.NewOutgoingContext(ctx, md), &pb.ProcessRequestRequest{ConversationId: h.old.Conversation, Input: input})
			if err != nil {
				t.Fatal(err)
			}
			var appendCtx context.Context
			select {
			case appendCtx = <-atBoundary:
			case <-h.ctx.Done():
				t.Fatal("input did not reach SQLite boundary:", h.ctx.Err())
			}
			w, _ := appendCtx.Value(foregroundKey{}).(*foregroundWork)
			if w == nil || w.owner != h.old || w.scope == nil {
				t.Fatalf("missing exact-owner foreground scope: %+v", w)
			}
			if d := w.ticket.Diagnostic(); d.OriginalOwner != h.old || d.Scope.Sealed || d.Scope.UnreportedWrites != 1 || d.Scope.OutstandingJoins != 1 || d.Scope.UnknownWrites != 0 {
				t.Fatalf("input not registered before storage response: %+v", d)
			}
			checkTurns := func(contents ...string) {
				t.Helper()
				turns, err := h.b.coexistence.store.GetTurns(h.ctx, h.old.Conversation)
				if err != nil || len(turns) != len(contents) {
					t.Fatalf("durable turns: %+v (%v); want %q", turns, err, contents)
				}
				for i, content := range contents {
					if turns[i].Role != "user" || turns[i].Content != content {
						t.Fatalf("durable turn %d: %+v; want user %q", i, turns[i], content)
					}
				}
			}
			observeClose := func(want pb.TerminalCloseState) {
				t.Helper()
				reply, err := h.source.ObserveTerminalClose(h.ctx, &pb.ObserveTerminalCloseRequest{Target: s.coexistence.controlIdentity(), Owner: wireOwner(h.old)})
				if err != nil || reply.GetState() != want {
					t.Fatalf("close for %v: %v (%v); want %v", h.old, reply, err, want)
				}
			}
			h.closeTerminal(t)
			observeClose(terminalPending)
			h.durable(t, "owned", h.old.Host, h.old.Epoch)
			if tc.lost {
				// Independent read is an assertion, not acknowledgement or reconciliation.
				checkTurns(input)
			} else {
				checkTurns()
				cancel()
				phase1Wait(t, h.ctx, appendCtx.Done(), "server observed foreground cancellation before SQLite append")
			}
			proceed()
			wantStatus, wantUnknown := codes.Canceled, 0
			if tc.lost {
				wantStatus, wantUnknown = codes.Internal, 1
			}
			for {
				resp, err := stream.Recv()
				if err != nil {
					if status.Code(err) != wantStatus {
						t.Errorf("foreground status: %v; want %v", err, wantStatus)
					}
					break
				}
				if resp.GetFinalResponse() != nil {
					t.Error("failed input reported a final response")
				}
			}
			joinHandler()
			d := w.ticket.Diagnostic()
			if d.OriginalOwner != h.old || !d.Scope.Sealed || d.Scope.UnknownWrites != wantUnknown || d.Unresolved != tc.lost || d.Scope.UnreportedWrites != 0 || d.Scope.RequiredWritesPending != 0 || d.Scope.PendingHandoffs != 0 || d.Scope.OutstandingJoins != 0 {
				t.Errorf("wrong sealed input scope: %+v", d)
			}
			if tc.lost {
				if d.FirstFailure.Category != broker.CauseTurnWrite || d.FirstUnresolvedReason != broker.CauseTurnWrite {
					t.Errorf("missing user turn-write provenance: %+v", d)
				}
				observeClose(terminalBlocked)
				h.resume(t, true)
				checkTurns(input)
			} else {
				phase1Wait(t, h.ctx, cleanup, "source teardown after pre-write refusal")
				s.coexistence.mu.Lock()
				s.coexistence.mu.Unlock()
				observeClose(terminalComplete)
				h.durable(t, "released", h.old.Host, h.old.Epoch)
				checkTurns()
				// Also proves the old store-bound capability cannot write after B
				// acquires the exact conversation under a new epoch.
				h.resume(t, false)
				checkTurns("fresh-owner check")
			}
			if runs.Load() != 1 || entered.Load() != 1 {
				t.Fatalf("input repeated: runner calls=%d foreground append calls=%d", runs.Load(), entered.Load())
			}
		})
	}
}
