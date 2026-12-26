package server

import (
	"context"
	"errors"
	"io"
	"path/filepath"
	"slices"
	"strings"
	"testing"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/broker"
	pb "cercano/source/server/pkg/proto"
	"google.golang.org/adk/session"
	"google.golang.org/grpc/metadata"
)

// inputRouter is comparable, as the agent requires when a provider fails.
type inputRouter struct{ overlapRouter }

func (r *inputRouter) SelectProvider(*agent.Request, agent.Intent) (agent.TurnRunner, error) {
	return r, nil
}
func (r *inputRouter) Tiers() agent.Tiers { return agent.Tiers{Open: r} }

// Without a tool loop, an admitted question must be durable before the provider
// runs. Canceling or replacing the turn must not lose it, and must not record a
// reply the user never received.
func TestForegroundAgentInputSurvivesInterruption(t *testing.T) {
	const input1, reply1, input2, reply2 = "question one", "reply one", "question two", "reply two"
	for _, tc := range []struct {
		name           string
		clientCanceled bool // cancel the first request before sending the second
		lateReply      bool // provider ignores cancellation and still answers
	}{
		{name: "client-canceled", clientCanceled: true},
		{name: "replaced"},
		{name: "replaced-with-late-reply", lateReply: true},
	} {
		for _, unary := range []bool{false, true} {
			t.Run(tc.name+map[bool]string{false: "/stream", true: "/unary"}[unary], func(t *testing.T) {
				for _, key := range []string{"HOME", "XDG_CONFIG_HOME", "XDG_DATA_HOME"} {
					t.Setenv(key, t.TempDir())
				}
				h := newPhase1CloseHarness(t)
				// Read through the destination's independent SQLite connection.
				durable := func() []string {
					turns, err := h.b.coexistence.store.GetTurns(h.ctx, h.old.Conversation)
					if err != nil {
						t.Error(err)
					}
					out := []string{}
					for _, turn := range turns {
						out = append(out, turn.Role+": "+turn.Content)
					}
					return out
				}
				type call struct {
					ctx     context.Context
					prompt  string
					durable []string
				}
				firstCall, secondCall := make(chan call, 1), make(chan call, 1)
				gate, release := phase1Barrier()
				provider := &inputRouter{overlapRouter{func(ctx context.Context, req *agent.Request) (*agent.Response, error) {
					c := call{ctx, req.Input, durable()}
					if strings.HasSuffix(req.Input, input2) {
						secondCall <- c
						return &agent.Response{Output: reply2}, nil
					}
					firstCall <- c
					if tc.lateReply {
						<-gate
						return &agent.Response{Output: reply1}, nil
					}
					<-ctx.Done()
					return nil, ctx.Err()
				}}}
				dir := t.TempDir()
				ag := agent.NewAgent(provider, nil,
					agent.WithPersistentStore(h.a.coexistence.store),
					agent.WithConversationStore(agent.NewConversationStore(session.InMemoryService(), 3)))
				s := NewServerWithLogs(ag, nil, nil, nil, nil, filepath.Join(dir, "routing"), filepath.Join(dir, "failures"))
				s.coexistence = h.a.coexistence
				h.a = s
				t.Cleanup(func() { _ = s.Shutdown() })
				cleanup := make(chan struct{})
				s.coexistence.options.Cleanup = func(context.Context, broker.Owner) error { close(cleanup); return nil }
				h.serve(t)
				conn, joinHandlers := deliveryLossConn(t, s)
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
				await := func(ch <-chan call, name string) call {
					t.Helper()
					select {
					case c := <-ch:
						return c
					case <-h.ctx.Done():
						t.Fatalf("%s never reached the provider", name)
						return call{}
					}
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
				first := await(firstCall, "first turn")
				if want := []string{"user: " + input1}; !slices.Equal(first.durable, want) {
					t.Errorf("durable when provider was called = %q, want %q", first.durable, want)
				}
				if tc.clientCanceled {
					cancel1()
					phase1Wait(t, h.ctx, first.ctx.Done(), "client cancellation")
					if err := join(done1, "first turn"); err == nil {
						t.Error("canceled turn reported success")
					}
				}
				if err := join(send(h.ctx, input2), "second turn"); err != nil {
					t.Errorf("second turn failed: %v", err)
				}
				phase1Wait(t, h.ctx, first.ctx.Done(), "first turn canceled")
				release()
				if !tc.clientCanceled {
					_ = join(done1, "first turn")
				}
				joinHandlers()

				second := await(secondCall, "second turn")
				if strings.Count(second.prompt, input1) != 1 || strings.Count(second.prompt, input2) != 1 || strings.Contains(second.prompt, "Assistant:") {
					t.Errorf("second prompt must hold each question once and no reply: %q", second.prompt)
				}
				if got, want := durable(), []string{"user: " + input1, "user: " + input2, "assistant: " + reply2}; !slices.Equal(got, want) {
					t.Errorf("durable turns = %q, want %q", got, want)
				}
				for name, ctx := range map[string]context.Context{"first": first.ctx, "second": second.ctx} {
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
