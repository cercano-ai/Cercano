package server

import (
	"context"
	"errors"
	"io"
	"net"
	"path/filepath"
	"sync/atomic"
	"testing"
	"time"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/runner"
	"cercano/source/server/pkg/devhostauth"
	pb "cercano/source/server/pkg/proto"
	"google.golang.org/grpc"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/credentials/insecure"
	"google.golang.org/grpc/metadata"
	"google.golang.org/grpc/status"
	"google.golang.org/protobuf/proto"
)

func TestPhase7ResumeDuringForegroundInputAppend(t *testing.T) {
	for _, tc := range []struct {
		name                       string
		lost, early, rejectRelease bool
	}{
		{name: "acknowledged"},
		{name: "lost-storage-ack", lost: true},
		{name: "early-cleanup-acknowledged", early: true},
		{name: "early-cleanup-lost-storage-ack", early: true, lost: true},
		{name: "early-cleanup-rejected-release", early: true, rejectRelease: true},
	} {
		t.Run(tc.name, func(t *testing.T) {
			t.Setenv("CERCANO_DISABLE_CREDENTIALS", "1")
			for _, key := range []string{"HOME", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_STATE_HOME", "XDG_CACHE_HOME"} {
				t.Setenv(key, t.TempDir())
			}
			h := newPhase1CloseHarness(t)
			lost := tc.lost
			const input = "foreground input admitted before close"
			gate, release := phase1Barrier()
			committed := make(chan struct{}, 1)
			var appends atomic.Int32
			sqlite := h.a.coexistence.store.(foregroundInputSQLite)
			store := foregroundInputAckStore{foregroundInputSQLite: sqlite, appendInput: func(ctx context.Context, turn conversation.Turn) conversation.StorageResult {
				if appends.Add(1) != 1 || turn.ConversationID != h.old.Conversation || turn.Role != "user" || turn.Content != input {
					t.Errorf("unexpected foreground append: %+v", turn)
					return conversation.NewStorageResult(conversation.OutcomeUnknown, errors.New("unexpected append"))
				}
				r := sqlite.AppendResult(ctx, turn)
				if r.Evidence() != conversation.OutcomeCommitted || r.Err != nil {
					t.Errorf("SQLite commit: %+v", r)
					return r
				}
				committed <- struct{}{}
				<-gate // Hold the real storage result before the foreground producer sees it.
				if lost {
					return conversation.NewStorageResult(conversation.OutcomeUnknown, errors.New("injected lost foreground append acknowledgment"))
				}
				return r
			}}
			dir := t.TempDir()
			s := NewServerWithLogs(agent.NewAgent(nil, nil, agent.WithPersistentStore(store)), nil, nil, nil, nil, filepath.Join(dir, "routing"), filepath.Join(dir, "failures"))
			s.coexistence = h.a.coexistence
			h.a = s
			t.Cleanup(func() { _ = s.Shutdown() })
			s.SetCloudLLMProvider(&scriptedProvider{})
			s.SetToolRegistry(agenttools.NewRegistry())
			// Use the host's actual user-persistence callback without inference or a
			// second (assistant) write that could obscure which producer held the close.
			s.inProcessRunner = foregroundInputRunner(func(ctx context.Context, req runner.Request, persist runner.PersistFunc) (runner.Result, error) {
				persist(llm.Message{Role: llm.Role(req.InputRole), Blocks: agent.UserMessage(req.Input, req.Images).Blocks})
				return runner.Result{FinalText: "fixture completion", Model: "fixture"}, nil
			})
			var cleanups atomic.Int32
			cleanupEntered, cleanupReturned := make(chan struct{}), make(chan struct{})
			cleanupGate, finishCleanup := phase1Barrier()
			s.coexistence.options.Cleanup = func(_ context.Context, owner broker.Owner) error {
				if owner != h.old {
					t.Errorf("cleanup for wrong epoch: %+v", owner)
				}
				if cleanups.Add(1) != 1 {
					return errors.New("unexpected duplicate cleanup")
				}
				close(cleanupEntered)
				defer close(cleanupReturned)
				if tc.early {
					<-cleanupGate
				}
				return nil
			}
			l := s.coexistence
			earlyExit := false
			// Register between backing-resource cleanup and the gRPC cleanups.
			// Stop joins the handlers (including a release whose reply may not have
			// arrived), but not the independently dispatched drain callback.
			t.Cleanup(func() {
				ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
				defer cancel()
				defer finishCleanup()
				state := func() pb.TerminalCloseState { return l.terminalCloses.observe(h.old) }
				checkOwner := func(want string) {
					t.Helper()
					row, err := conversation.ReadOwnership(ctx, h.b.coexistence.store, h.old.Conversation)
					if err != nil || row.State != want || row.Owner != h.old.Host || row.Epoch != h.old.Epoch {
						t.Errorf("cleanup: durable %s/%s/%s: %+v (%v)", want, h.old.Host, h.old.Epoch, row, err)
					}
				}
				initial := state()
				if lost || initial == terminalNoEvidence {
					if earlyExit {
						want := terminalNoEvidence
						switch {
						case lost:
							want = terminalBlocked
						case !tc.rejectRelease:
							t.Error("accepted close had no drain evidence at teardown")
						}
						if initial != want || cleanups.Load() != 0 {
							t.Errorf("cleanup without drain completion: state=%v, cleanups=%d; want %v and no cleanup", initial, cleanups.Load(), want)
						}
						checkOwner("owned")
					}
					return
				}
				if earlyExit && tc.rejectRelease {
					t.Errorf("rejected release left drain evidence: %v", initial)
				}
				if earlyExit {
					phase1Wait(t, ctx, cleanupEntered, "accepted drain reached its cleanup hook")
					// Both transports are stopped and the durable release is visible,
					// but the real drain callback is still inside the gated hook.
					checkOwner("released")
					if got := state(); got != terminalPending {
						t.Errorf("held drain after transport stop and release: %v, want pending", got)
					}
				}
				joinDrain := func() {
					finishCleanup()
					phase1Wait(t, ctx, cleanupReturned, "accepted drain ran its cleanup hook")
					// The hook returns before the drain completes its host ticket and
					// publishes COMPLETE. Join the callback's lifecycle critical section.
					l.mu.Lock()
					l.mu.Unlock()
				}
				joinDrain()
				if got := state(); got != terminalComplete || cleanups.Load() != 1 {
					t.Errorf("backing fixture teardown before accepted drain completed: state=%v, cleanups=%d", got, cleanups.Load())
				}
			})
			pending := make(chan struct{})
			var polls atomic.Int32
			sourceID := s.coexistence.controlIdentity()
			source, sourceEndpoint, dialSource := servePhase7InputHost(t, s, grpc.ChainUnaryInterceptor(func(ctx context.Context, req any, info *grpc.UnaryServerInfo, next grpc.UnaryHandler) (any, error) {
				if info.FullMethod != pb.Agent_ObserveTerminalClose_FullMethodName {
					return next(ctx, req)
				}
				observe := req.(*pb.ObserveTerminalCloseRequest)
				if !proto.Equal(observe.Target, sourceID) || !proto.Equal(observe.Owner, wireOwner(h.old)) {
					t.Errorf("observation did not name the exact source and owner: %v", observe)
					return nil, status.Error(codes.FailedPrecondition, "wrong source epoch")
				}
				out, err := next(ctx, req)
				if r, ok := out.(*pb.ObserveTerminalCloseResponse); ok && err == nil && r.GetState() == terminalPending && polls.Add(1) == 2 {
					// Reaching the second PENDING response proves the destination
					// retried after the first; delivery of the second is not required.
					close(pending)
				}
				return out, err
			}))
			dest, destEndpoint, _ := servePhase7InputHost(t, h.b)
			h.source = source
			setResumeSource(h.b, s, sourceEndpoint)
			h.b.coexistence.options.ControlDial = func(_ context.Context, endpoint string, identity *pb.LifecycleIdentity) (*grpc.ClientConn, error) {
				if endpoint != sourceEndpoint || !proto.Equal(identity, sourceID) {
					return nil, status.Error(codes.PermissionDenied, "not the fixture source")
				}
				return dialSource(grpc.WithChainUnaryInterceptor(func(ctx context.Context, method string, req, reply any, cc *grpc.ClientConn, invoke grpc.UnaryInvoker, opts ...grpc.CallOption) error {
					switch method {
					case pb.Agent_GetDevelopmentHostIdentity_FullMethodName, pb.Agent_ObserveTerminalClose_FullMethodName:
						return invoke(ctx, method, req, reply, cc, opts...)
					default:
						t.Errorf("resume attempted non-observation source RPC: %s", method)
						return status.Error(codes.PermissionDenied, "fixture only allows source observation")
					}
				}))
			}
			h.b.coexistence.options.RecoverySelection = func(context.Context, string) (*pb.LifecycleRecoverySelection, error) {
				t.Error("ordinary terminal wait attempted recovery discovery")
				return nil, status.Error(codes.PermissionDenied, "no recovery in fixture")
			}
			h.b.coexistence.options.RecoverySource = &containedFixture{refuse: true, beforeStop: func() { t.Error("resume attempted automatic source stop") }}
			defer release()
			ctx, cancel := context.WithCancel(h.ctx)
			defer cancel()
			md, _ := metadata.FromIncomingContext(foregroundBinding(ctx, h.old))
			stream, err := source.StreamProcessRequest(metadata.NewOutgoingContext(ctx, md), &pb.ProcessRequestRequest{ConversationId: h.old.Conversation, Input: input})
			if err != nil {
				t.Fatal(err)
			}
			phase1Wait(t, ctx, committed, "foreground SQLite commit before acknowledgment")
			if tc.rejectRelease {
				// Omit the terminal binding so the real RPC fails before starting
				// a drain, even though the append is still held.
				reply, err := source.LifecycleRelease(ctx, &pb.LifecycleControlRequest{Target: sourceID, Source: sourceID, Owner: wireOwner(h.old)})
				if reply != nil || status.Code(err) != codes.InvalidArgument {
					t.Fatalf("expected pre-acceptance rejection: %v (%v)", reply, err)
				}
				earlyExit = true
				return
			}
			h.closeTerminal(t)
			req := resumeRequest(h.b, destEndpoint)
			req.Requester = h.b.coexistence.controlIdentity()
			type result struct {
				reply *pb.LifecycleControlResponse
				err   error
			}
			done := make(chan result, 1)
			joined := make(chan struct{})
			go func() {
				defer close(joined)
				reply, err := dest.LifecycleResume(ctx, req)
				done <- result{reply, err}
			}()
			defer func() { cancel(); <-joined }()
			select {
			case got := <-done:
				t.Fatalf("resume returned before waiting on source: %v (%v)", got.reply, got.err)
			case <-pending:
			case <-ctx.Done():
				t.Fatal("destination did not poll the pending source:", ctx.Err())
			}
			h.durable(t, "owned", h.old.Host, h.old.Epoch)
			checkTurns := func(want ...string) {
				t.Helper()
				turns, err := h.b.coexistence.store.GetTurns(ctx, h.old.Conversation)
				if err != nil || len(turns) != len(want) {
					t.Fatalf("durable turns: %+v (%v); want %q", turns, err, want)
				}
				for i, turn := range turns {
					if turn.Role != "user" || turn.Content != want[i] || turn.ConversationID != h.old.Conversation {
						t.Fatalf("durable turn %d: %+v; want user %q", i, turn, want[i])
					}
				}
			}
			checkTurns(input) // A second connection sees the row, but cannot acknowledge it.
			select {
			case got := <-done:
				t.Fatalf("resume returned with acknowledgment withheld: %v (%v)", got.reply, got.err)
			default:
			}
			if tc.early {
				// Simulate a test returning with the append still held. The deferred
				// cancel/join runs before opening the append gate, so resume cannot
				// race this probe by acquiring a fresh owner after release.
				earlyExit = true
				return
			}
			release()
			finals := 0
			for {
				resp, err := stream.Recv()
				if err != nil {
					if (lost && status.Code(err) != codes.Internal) || (!lost && err != io.EOF) {
						t.Fatalf("foreground stream ended unexpectedly: %v", err)
					}
					break
				}
				if resp.GetFinalResponse() != nil {
					finals++
				}
			}
			var got result
			select {
			case got = <-done:
			case <-ctx.Done():
				t.Fatal("resume did not finish after producer returned:", ctx.Err())
			}
			if appends.Load() != 1 {
				t.Fatalf("foreground append ran %d times", appends.Load())
			}
			if lost {
				if finals != 0 || got.reply != nil || status.Code(got.err) != codes.FailedPrecondition || status.Convert(got.err).Message() != "pending terminal close is now blocked" || cleanups.Load() != 0 {
					t.Fatalf("lost ack did not block the waiting destination: finals=%d resume=%v (%v) cleanups=%d", finals, got.reply, got.err, cleanups.Load())
				}
				h.durable(t, "owned", h.old.Host, h.old.Epoch)
				r, err := source.ObserveTerminalClose(ctx, &pb.ObserveTerminalCloseRequest{Target: sourceID, Owner: wireOwner(h.old)})
				if err != nil || r.GetState() != terminalBlocked {
					t.Fatalf("still-serving source must report blocked: %v (%v)", r, err)
				}
				checkTurns(input)
				return
			}
			r := got.reply
			fresh := controlOwner(&pb.LifecycleControlRequest{Owner: r.GetOwner()})
			if finals != 1 || got.err != nil || !r.GetReady() || !r.GetCurrentOwner() || r.GetPending() || r.GetConfirmationRequired() || r.GetOriginalRecovery() != nil || r.GetOperationId() != "" || r.GetReceipt() != "" || fresh.Conversation != h.old.Conversation || fresh.Host != req.Target.Host || fresh.Epoch == "" || fresh.Epoch == h.old.Epoch || cleanups.Load() != 1 {
				t.Fatalf("not an ordinary fresh acquisition: finals=%d resume=%v (%v) cleanups=%d", finals, r, got.err, cleanups.Load())
			}
			h.durable(t, "owned", fresh.Host, fresh.Epoch)
			checkTurns(input)
			next := conversation.Turn{ConversationID: fresh.Conversation, Role: "user", Content: "fresh-owner write"}
			if err := sqlite.Append(h.stale, next); err == nil {
				t.Fatal("stale source capability accepted a write")
			}
			work, ticket, err := h.b.BeginRetainedWork(ctx, fresh, broker.PersistenceWork)
			if err != nil {
				t.Fatal(err)
			}
			if err := h.b.coexistence.store.Append(work, next); err != nil {
				t.Fatal(err)
			}
			if err := ticket.Complete(); err != nil {
				t.Fatal(err)
			}
			checkTurns(input, next.Content)
		})
	}
}

func servePhase7InputHost(t *testing.T, s *Server, extra ...grpc.ServerOption) (pb.AgentClient, string, func(...grpc.DialOption) (*grpc.ClientConn, error)) {
	t.Helper()
	token := filepath.Join(t.TempDir(), "token")
	if err := devhostauth.Create(token); err != nil {
		t.Fatal(err)
	}
	auth, err := devhostauth.Load(s.coexistence.options.Host, token)
	if err != nil {
		t.Fatal(err)
	}
	s.coexistence.options.ControlAuthorize = auth.Authorize
	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	transport := grpc.NewServer(append(append(auth.ServerOptions(), grpc.WaitForHandlers(true)), extra...)...)
	pb.RegisterAgentServer(transport, s)
	served := make(chan struct{})
	go func() { defer close(served); _ = transport.Serve(listener) }()
	t.Cleanup(func() { transport.Stop(); <-served })
	endpoint := listener.Addr().String()
	dial := func(extra ...grpc.DialOption) (*grpc.ClientConn, error) {
		opts := append(auth.DialOptions(), grpc.WithTransportCredentials(insecure.NewCredentials()), grpc.WithNoProxy())
		return grpc.NewClient(endpoint, append(opts, extra...)...)
	}
	conn, err := dial()
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { _ = conn.Close() })
	return pb.NewAgentClient(conn), endpoint, dial
}
