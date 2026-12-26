package server

import (
	"context"
	"path/filepath"
	"sync/atomic"
	"testing"
	"time"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/runner"
	pb "cercano/source/server/pkg/proto"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
)

// A request refused because an earlier save is outstanding must fail before it
// writes or runs anything, even though its client is still connected. It must
// not keep the conversation from being used or released once the save finishes.
func TestRequestRefusedWhileEarlierSaveOutstanding(t *testing.T) {
	for _, tc := range []struct {
		name            string
		unary, toolLoop bool
	}{
		{name: "tool-loop", toolLoop: true},
		{name: "agent-stream"},
		{name: "agent-unary", unary: true},
	} {
		t.Run(tc.name, func(t *testing.T) {
			for _, key := range []string{"HOME", "XDG_CONFIG_HOME", "XDG_DATA_HOME"} {
				t.Setenv(key, t.TempDir())
			}
			h := newPhase1CloseHarness(t)
			conv := h.old.Conversation
			var runs atomic.Int32
			provider := overlapRouter{func(context.Context, *agent.Request) (*agent.Response, error) {
				runs.Add(1)
				return &agent.Response{Output: "reply"}, nil
			}}
			dir := t.TempDir()
			ag := agent.NewAgent(provider, nil, agent.WithPersistentStore(h.a.coexistence.store))
			s := NewServerWithLogs(ag, nil, nil, nil, nil, filepath.Join(dir, "routing"), filepath.Join(dir, "failures"))
			s.coexistence = h.a.coexistence
			t.Cleanup(func() { _ = s.Shutdown() })
			if tc.toolLoop {
				s.SetCloudLLMProvider(&scriptedProvider{})
				s.SetToolRegistry(agenttools.NewRegistry())
				s.inProcessRunner = foregroundInputRunner(func(context.Context, runner.Request, runner.PersistFunc) (runner.Result, error) {
					runs.Add(1)
					return runner.Result{FinalText: "reply", Model: "synthetic"}, nil
				})
			}
			send := func() <-chan error {
				req := &pb.ProcessRequestRequest{ConversationId: conv, Input: "question", DebugMode: true, WorkDir: dir}
				out := make(chan error, 1)
				go func() {
					ctx := foregroundBinding(h.ctx, h.old)
					if tc.unary {
						_, err := s.ProcessRequest(ctx, req)
						out <- err
						return
					}
					out <- s.StreamProcessRequest(req, newCollectingStream(ctx))
				}()
				return out
			}
			wait := func(out <-chan error) error {
				t.Helper()
				select {
				case err := <-out:
					return err
				case <-h.ctx.Done():
					t.Fatal("request did not finish")
					return nil
				}
			}
			state := func() (string, []conversation.Turn) {
				t.Helper()
				info, err := s.coexistence.store.Get(h.ctx, conv)
				if err != nil {
					t.Fatal(err)
				}
				turns, err := s.coexistence.store.GetTurns(h.ctx, conv)
				if err != nil {
					t.Fatal(err)
				}
				return info.DevWorkDir, turns
			}

			_, gen, release := s.turnBroker.BeginTurn(h.ctx, conv)
			defer release()
			done, ok := s.turnBroker.BeginWrite(conv, gen)
			if !ok {
				t.Fatal("live save refused")
			}
			refused := send()
			for s.turnIsCurrent(conv, gen) {
				select {
				case err := <-refused:
					t.Fatalf("request ended before taking the turn: %v", err)
				case <-time.After(time.Millisecond):
				}
			}
			// End the wait now rather than after the full budget.
			s.turnBroker.CancelTurn(conv)
			err := wait(refused)
			if status.Code(err) != codes.Aborted {
				t.Errorf("refused request error = %v, want Aborted", err)
			}
			if workDir, turns := state(); workDir != "" || len(turns) != 0 || runs.Load() != 0 {
				t.Errorf("refused request had effects: dev dir %q, turns %+v, runs %d", workDir, turns, runs.Load())
			}

			done()
			if err := wait(send()); err != nil {
				t.Errorf("retry after the save finished: %v", err)
			}
			if runs.Load() != 1 {
				t.Errorf("runs after retry = %d, want 1", runs.Load())
			}
			s.taskWakeWG.Wait()
			if err := s.ReleaseRetained(h.stale, h.old, nil); err != nil {
				t.Errorf("refused request still holds the conversation: %v", err)
			}
		})
	}
}
