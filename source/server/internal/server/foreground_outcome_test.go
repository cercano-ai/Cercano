package server

import (
	"context"
	"encoding/json"
	"errors"
	"io"
	"path/filepath"
	"strings"
	"testing"

	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/metadata"
	"google.golang.org/grpc/status"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	persistsvc "cercano/source/server/internal/hostsvc/persistence"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/runner"
	pb "cercano/source/server/pkg/proto"
)

// Hide result methods to model a legacy adapter that loses its response after
// delegating to SQLite. Reading the row is an assertion, not reconciliation.
type lostTurnResponse struct{ conversation.Store }

func (s lostTurnResponse) Append(ctx context.Context, t conversation.Turn) error {
	if err := s.Store.Append(ctx, t); err != nil {
		return err
	}
	return errors.New("response lost")
}
func TestForegroundCallbackCloseResume(t *testing.T) {
	for _, mode := range []string{"encoding", "early-legacy-error", "late-legacy-error", "other-encoding", "response-loss", "schedule", "committed"} {
		t.Run(mode, func(t *testing.T) {
			h := newPhase1CloseHarness(t)
			cleanupEntered := make(chan struct{})
			h.a.coexistence.options.Cleanup = func(context.Context, broker.Owner) error {
				close(cleanupEntered)
				return nil
			}
			h.serve(t)
			defer func() {
				h.a.coexistence.mu.Lock()
				h.a.coexistence.mu.Unlock()
			}()
			st := h.a.coexistence.store
			opts := []agent.AgentOption{agent.WithPersistentStore(st)}
			if mode == "response-loss" {
				opts = []agent.AgentOption{agent.WithPersistentStore(lostTurnResponse{st})}
			}
			if mode == "schedule" {
				opts = append(opts, agent.WithOwnedScheduling(&agent.OwnedScheduling{Recap: func(context.Context, string) error { return context.Canceled }}))
			}
			ag := agent.NewAgent(nil, nil, opts...)
			h.a.persistSvc = persistsvc.New(ag, nil, nil, nil, nil, nil, nil, nil)
			ctx, w, err := h.a.beginForegroundTurn(foregroundBinding(h.ctx, h.old), h.old.Conversation)
			if err != nil {
				t.Fatal(err)
			}
			h.closeTerminal(t)
			h.durable(t, "owned", h.old.Host, h.old.Epoch)
			ctx = context.WithoutCancel(ctx)
			block := llm.Block{Type: llm.BlockText, Text: "output"}
			want := 1
			malformed := mode == "encoding" || mode == "early-legacy-error" || mode == "late-legacy-error"
			if malformed || mode == "other-encoding" {
				block = llm.Block{Type: llm.BlockToolUse, ToolInput: json.RawMessage(`{"private marker":`)}
				want = 0
			}
			if mode == "other-encoding" {
				block.Type = llm.BlockText // Same RawMessage error, but not a tool-use block.
			}
			independent := errors.New("independent write")
			if mode == "early-legacy-error" {
				persistsvc.ReportWriteFailure(ctx, independent)
			}
			h.a.persistTurn(ctx, h.old.Conversation, llm.Message{Role: llm.RoleAssistant, Blocks: []llm.Block{block}})
			if mode == "late-legacy-error" {
				persistsvc.ReportWriteFailure(ctx, independent)
			}
			turns, err := st.GetTurns(h.ctx, h.old.Conversation)
			if err != nil || len(turns) != want {
				t.Fatalf("turns=%d err=%v", len(turns), err)
			}
			if (w.check() != nil) != (mode != "committed") {
				t.Fatal("wrong response gate")
			}
			w.finish()
			d := w.ticket.Diagnostic()
			if d.OriginalOwner != h.old || !d.Scope.Sealed {
				t.Fatalf("wrong scope %+v", d)
			}
			unknown := mode == "early-legacy-error" || mode == "late-legacy-error" || mode == "response-loss"
			wantUnknown := 0
			if unknown {
				wantUnknown = 1
			}
			if d.Scope.UnknownWrites != wantUnknown || d.Unresolved != unknown {
				t.Fatalf("wrong uncertainty %+v", d)
			}
			pending := 0
			if mode == "schedule" || mode == "other-encoding" {
				pending = 1
			}
			if d.Scope.PendingHandoffs != pending {
				t.Fatalf("handoff: %+v", d.Scope)
			}
			if !unknown && pending == 0 {
				// The RPC acknowledges terminal close before storage release. Wait for
				// the teardown callback, then join the source lifecycle critical section.
				phase1Wait(t, h.ctx, cleanupEntered, "source teardown")
				h.a.coexistence.mu.Lock()
				h.a.coexistence.mu.Unlock()
				h.durable(t, "released", h.old.Host, h.old.Epoch)
			}
			h.resume(t, unknown || pending != 0)
		})
	}
}

// Inject at the runner/host persistence boundary: provider stream collectors may
// envelope invalid JSON before it ever reaches this callback.
func TestForegroundTerminalDrain(t *testing.T) {
	for _, mode := range []string{"committed", "encoding", "encoding-with-runner-error", "response-loss", "early-independent-error", "late-independent-error"} {
		t.Run(mode, func(t *testing.T) {
			h := newPhase1CloseHarness(t)
			st := h.a.coexistence.store
			var persistStore conversation.Store = st
			if mode == "response-loss" {
				persistStore = lostTurnResponse{st}
			}
			dir := t.TempDir()
			s := NewServerWithLogs(agent.NewAgent(nil, nil, agent.WithPersistentStore(persistStore)), nil, nil, nil, nil, filepath.Join(dir, "routing"), filepath.Join(dir, "failures"))
			s.coexistence = h.a.coexistence
			s.installLifecycleDiagnostics()
			h.a = s
			t.Cleanup(func() { _ = s.Shutdown() })
			cleanupEntered := make(chan struct{})
			s.coexistence.options.Cleanup = func(context.Context, broker.Owner) error {
				close(cleanupEntered)
				return nil
			}
			h.serve(t)
			s.SetCloudLLMProvider(&scriptedProvider{})
			s.toolSvc.SetRegistry(agenttools.NewRegistry())
			proceed, allowPersist := phase1Barrier()
			finish, allowReturn := phase1Barrier()
			defer func() {
				allowReturn()
				allowPersist()
			}()
			entered := make(chan *foregroundWork, 1)
			callbackDone := make(chan struct{})
			const privateMarker = "private-input-marker"
			const unsaved = "assistant output was not saved (malformed tool input)"
			earlyError := mode == "early-independent-error"
			lateError := mode == "late-independent-error"
			runnerError := mode == "encoding-with-runner-error"
			malformed := mode == "encoding" || runnerError || earlyError || lateError
			s.inProcessRunner = ownedWakeRunner(func(ctx context.Context, persist runner.PersistFunc) (runner.Result, error) {
				entered <- ctx.Value(foregroundKey{}).(*foregroundWork)
				<-proceed
				block := llm.Block{Type: llm.BlockText, Text: "output"}
				if malformed {
					block = llm.Block{Type: llm.BlockToolUse, ToolInput: json.RawMessage(`{"` + privateMarker + `":`)}
				}
				if earlyError {
					persistsvc.ReportWriteFailure(ctx, errors.New("independent write"))
				}
				persist(llm.Message{Role: llm.RoleAssistant, Blocks: []llm.Block{block}})
				if lateError {
					persistsvc.ReportWriteFailure(ctx, errors.New("independent write"))
				}
				close(callbackDone)
				<-finish
				if runnerError {
					return runner.Result{}, errors.New("separate runner error")
				}
				return runner.Result{FinalText: "output", Model: "synthetic"}, nil
			})
			md, _ := metadata.FromIncomingContext(foregroundBinding(h.ctx, h.old))
			stream, err := h.source.StreamProcessRequest(metadata.NewOutgoingContext(h.ctx, md), &pb.ProcessRequestRequest{ConversationId: h.old.Conversation, Input: "hello"})
			if err != nil {
				t.Fatal(err)
			}
			var w *foregroundWork
			select {
			case w = <-entered:
			case <-h.ctx.Done():
				t.Fatal("runner did not enter:", h.ctx.Err())
			}
			h.closeTerminal(t)
			h.durable(t, "owned", h.old.Host, h.old.Epoch)
			allowPersist()
			phase1Wait(t, h.ctx, callbackDone, "persistence callback")
			atOccurrence := w.ticket.Diagnostic()
			if malformed {
				if atOccurrence.Scope.PendingHandoffs != 0 {
					t.Errorf("encoding left an unsettled handoff: %+v", atOccurrence.Scope)
				}
				wantCause, wantMutation := broker.CauseTurnEncoding, broker.MutationNeverEntered
				if earlyError {
					wantCause, wantMutation = broker.CauseUnknown, broker.MutationUnknown
				}
				if d := atOccurrence.FirstFailure; d.Category != wantCause || d.Mutation != wantMutation || d.At.IsZero() || status.Convert(w.check()).Message() != unsaved {
					t.Errorf("missing safe failure before runner return: diagnostic=%+v status=%v", d, w.check())
				}
			}
			h.durable(t, "owned", h.old.Host, h.old.Epoch)
			wantTurns := 1
			if malformed {
				wantTurns = 0
			}
			turns, err := st.GetTurns(h.ctx, h.old.Conversation)
			if err != nil || len(turns) != wantTurns {
				t.Errorf("turns=%d want=%d err=%v", len(turns), wantTurns, err)
			}
			allowReturn()
			var final bool
			for {
				resp, err := stream.Recv()
				if err != nil {
					if mode == "committed" {
						if err != io.EOF || !final {
							t.Errorf("committed stream: final=%t err=%v", final, err)
						}
					} else if final || status.Code(err) != codes.Internal || (malformed && status.Convert(err).Message() != unsaved) || strings.Contains(err.Error(), privateMarker) {
						t.Errorf("failed stream: final=%t err=%v", final, err)
					}
					break
				}
				final = final || resp.GetFinalResponse() != nil
			}
			blocked := mode == "response-loss" || earlyError || lateError
			d := w.ticket.Diagnostic()
			wantUnknown := 0
			if blocked {
				wantUnknown = 1
			}
			if d.OriginalOwner != h.old || !d.Scope.Sealed || d.Scope.PendingHandoffs != 0 || d.Scope.UnknownWrites != wantUnknown || d.Unresolved != blocked {
				t.Fatalf("wrong sealed scope: %+v", d)
			}
			if !blocked {
				phase1Wait(t, h.ctx, cleanupEntered, "source teardown")
				s.coexistence.mu.Lock()
				s.coexistence.mu.Unlock()
				h.durable(t, "released", h.old.Host, h.old.Epoch)
			}
			h.resume(t, blocked)
		})
	}
}
