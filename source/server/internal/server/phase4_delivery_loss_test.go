package server

import (
	"context"
	"net"
	"path/filepath"
	"sync/atomic"
	"testing"

	"google.golang.org/grpc"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/credentials/insecure"
	"google.golang.org/grpc/metadata"
	"google.golang.org/grpc/status"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/runner"
	pb "cercano/source/server/pkg/proto"
)

// Give Chat its own connection so losing it doesn't also disconnect the
// terminal control client. Stop joins in-flight handlers before store cleanup.
func deliveryLossConn(t *testing.T, s *Server) (*grpc.ClientConn, func()) {
	t.Helper()
	l, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	g := grpc.NewServer(grpc.WaitForHandlers(true))
	pb.RegisterAgentServer(g, s)
	done := make(chan struct{})
	go func() { defer close(done); _ = g.Serve(l) }()
	t.Cleanup(func() { g.Stop(); <-done })
	conn, err := grpc.NewClient(l.Addr().String(), grpc.WithTransportCredentials(insecure.NewCredentials()))
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { _ = conn.Close() })
	return conn, g.GracefulStop
}

func TestForegroundDeliveryLossSQLite(t *testing.T) {
	for _, mode := range []string{"acknowledged", "lost-storage-ack"} {
		t.Run(mode, func(t *testing.T) {
			t.Setenv("HOME", t.TempDir())
			t.Setenv("XDG_CONFIG_HOME", t.TempDir())
			t.Setenv("XDG_DATA_HOME", t.TempDir())
			h := newPhase1CloseHarness(t)
			lost := mode == "lost-storage-ack"
			var store conversation.Store = h.a.coexistence.store
			if lost {
				store = lostTurnResponse{store}
			}
			dir := t.TempDir()
			s := NewServerWithLogs(agent.NewAgent(nil, nil, agent.WithPersistentStore(store)), nil, nil, nil, nil, filepath.Join(dir, "routing"), filepath.Join(dir, "failures"))
			s.coexistence = h.a.coexistence
			s.installLifecycleDiagnostics()
			h.a = s
			t.Cleanup(func() { _ = s.Shutdown() })
			cleanup := make(chan struct{})
			s.coexistence.options.Cleanup = func(context.Context, broker.Owner) error { close(cleanup); return nil }
			s.SetCloudLLMProvider(&scriptedProvider{})
			s.SetToolRegistry(agenttools.NewRegistry())
			postAppend := make(chan context.Context, 1)
			gate, release := phase1Barrier()
			var runs atomic.Int32
			s.inProcessRunner = ownedWakeRunner(func(ctx context.Context, persist runner.PersistFunc) (runner.Result, error) {
				runs.Add(1)
				persist(llm.Message{Role: llm.RoleAssistant, Blocks: []llm.Block{{Type: llm.BlockText, Text: "output"}}})
				postAppend <- ctx
				<-gate
				return runner.Result{FinalText: "output", Model: "synthetic"}, nil
			})
			h.serve(t)
			conn, joinHandler := deliveryLossConn(t, s)
			defer release()
			md, _ := metadata.FromIncomingContext(foregroundBinding(h.ctx, h.old))
			stream, err := pb.NewAgentClient(conn).StreamProcessRequest(metadata.NewOutgoingContext(h.ctx, md), &pb.ProcessRequestRequest{ConversationId: h.old.Conversation, Input: "hello"})
			if err != nil {
				t.Fatal(err)
			}
			var runctx context.Context
			select {
			case runctx = <-postAppend:
			case <-h.ctx.Done():
				t.Fatal("append callback never returned")
			}
			w := runctx.Value(foregroundKey{}).(*foregroundWork)
			checkTurns := func(fresh bool) {
				t.Helper()
				turns, err := h.b.coexistence.store.GetTurns(h.ctx, h.old.Conversation)
				want := 1
				if fresh {
					want++
				}
				if err != nil || len(turns) != want || turns[0].Content != "output" || turns[0].Role != "assistant" || (fresh && turns[1].Content != "fresh-owner check") {
					t.Fatalf("unexpected durable turns: %+v, %v", turns, err)
				}
			}
			checkTurns(false)
			wantUnknown := 0
			if lost {
				wantUnknown = 1
			}
			if d := w.ticket.Diagnostic(); d.OriginalOwner != h.old || d.Scope.Sealed || d.Scope.UnknownWrites != wantUnknown || d.Unresolved != lost {
				t.Fatalf("before disconnect: %+v", d)
			}
			if err := runctx.Err(); err != nil {
				t.Fatalf("runner already canceled before disconnect: %v", err)
			}
			if err := conn.Close(); err != nil {
				t.Fatal(err)
			}
			phase1Wait(t, h.ctx, runctx.Done(), "server observed disconnect")
			for {
				resp, err := stream.Recv()
				if err != nil {
					if status.Code(err) != codes.Canceled {
						t.Fatalf("disconnect: %v", err)
					}
					break
				}
				if resp.GetFinalResponse() != nil {
					t.Fatal("final response delivered before runner returned")
				}
			}
			h.closeTerminal(t)
			h.durable(t, "owned", h.old.Host, h.old.Epoch)
			release()
			// Unlike client Recv, a graceful server stop joins the actual RPC handler.
			joinHandler()
			if d := w.ticket.Diagnostic(); d.OriginalOwner != h.old || !d.Scope.Sealed || d.Unresolved != lost || d.Scope.UnknownWrites != wantUnknown || d.Scope.OutstandingJoins != 0 || d.Scope.PendingHandoffs != 0 || d.Scope.UnreportedWrites != 0 {
				t.Fatalf("after disconnect: %+v", d)
			}
			if !lost {
				phase1Wait(t, h.ctx, cleanup, "source release")
				s.coexistence.mu.Lock()
				s.coexistence.mu.Unlock()
				h.durable(t, "released", h.old.Host, h.old.Epoch)
			}
			h.resume(t, lost)
			checkTurns(!lost)
			if n := runs.Load(); n != 1 {
				t.Fatalf("runner executed %d times", n)
			}
		})
	}
}
