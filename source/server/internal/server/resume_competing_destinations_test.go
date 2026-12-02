package server

import (
	"context"
	"os"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"cercano/source/server/internal/broker"
	pb "cercano/source/server/pkg/proto"
	"google.golang.org/grpc"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/credentials/insecure"
	"google.golang.org/grpc/metadata"
	"google.golang.org/grpc/status"
	"google.golang.org/protobuf/proto"
)

// Both destinations must independently receive PENDING for one exact close.
// Park their next real poll to order acquisition (not to simulate an OS-lock
// race), cancel just one server-side waiter, or let the same source host return
// at a new epoch before either waiter can act on the old completion.
func TestResumeCompetingTerminalCloseWaiters(t *testing.T) {
	for _, mode := range []string{"loser", "cancel-one", "source-aba"} {
		t.Run(mode, func(t *testing.T) {
			ctx, cancel := context.WithTimeout(t.Context(), 10*time.Second)
			defer cancel()
			ctx = metadata.AppendToOutgoingContext(ctx, "authorization", "fixture")
			a, b, c := lifecycleFixture(t)
			old, err := a.Retain(ctx, "chat")
			if err != nil {
				t.Fatal(err)
			}
			source, endpoint := serveCutoverFixture(t, a)
			authorize := func(ctx context.Context) error {
				m, _ := metadata.FromIncomingContext(ctx)
				if v := m.Get("authorization"); len(v) != 1 || v[0] != "fixture" {
					return status.Error(codes.Unauthenticated, "fixture credential required")
				}
				return nil
			}
			a.coexistence.options.ControlAuthorize = authorize
			var cleanups atomic.Int32
			cleaned := make(chan struct{})
			a.coexistence.options.Cleanup = func(_ context.Context, o broker.Owner) error {
				if o != old {
					t.Errorf("cleanup matched %+v, want %+v", o, old)
				}
				if cleanups.Add(1) == 1 {
					close(cleaned)
				}
				return nil
			}
			h := phase1CloseHarness{ctx: ctx, a: a, b: b, old: old, source: credentialedRelease{source}}
			_, ticket, err := a.BeginRetainedWork(ctx, old, broker.PersistenceWork)
			if err != nil {
				t.Fatal(err)
			}
			completed := false
			defer func() {
				if !completed {
					_ = ticket.Complete()
				}
				a.coexistence.mu.Lock()
				a.coexistence.mu.Unlock()
			}()
			h.closeTerminal(t)

			type result struct {
				reply *pb.LifecycleControlResponse
				err   error
			}
			type waiter struct {
				parked  <-chan struct{}
				proceed func()
				cancel  context.CancelFunc
				result  <-chan result
			}
			start := func(s *Server) waiter {
				client, destination := serveCutoverFixture(t, s)
				setResumeSource(s, a, endpoint)
				l := s.coexistence
				l.options.ControlAuthorize = authorize
				l.options.RecoverySource = &containedFixture{}
				l.options.RecoverySelection = func(context.Context, string) (*pb.LifecycleRecoverySelection, error) {
					t.Error("waiting destination attempted recovery discovery")
					return nil, status.Error(codes.Internal, "unexpected recovery discovery")
				}
				l.resumeJournalSync = func(f *os.File) error {
					t.Error("waiting destination attempted journal publication")
					return f.Sync()
				}
				parked := make(chan struct{})
				gate, proceed := phase1Barrier()
				var polls atomic.Int32
				l.options.ControlDial = func(_ context.Context, addr string, id *pb.LifecycleIdentity) (*grpc.ClientConn, error) {
					if addr != endpoint || !proto.Equal(id, a.coexistence.controlIdentity()) {
						return nil, status.Error(codes.PermissionDenied, "not the test source")
					}
					return grpc.NewClient(addr, grpc.WithTransportCredentials(insecure.NewCredentials()), grpc.WithUnaryInterceptor(func(ctx context.Context, method string, in, out any, cc *grpc.ClientConn, invoke grpc.UnaryInvoker, opts ...grpc.CallOption) error {
						if method != pb.Agent_ObserveTerminalClose_FullMethodName || !proto.Equal(in.(*pb.ObserveTerminalCloseRequest).GetOwner(), wireOwner(old)) {
							t.Errorf("unexpected source RPC or close selection: %s %v", method, in)
							return status.Error(codes.FailedPrecondition, "not the selected close observation")
						}
						poll := polls.Add(1)
						want := terminalPending
						if poll == 2 {
							close(parked)
							select {
							case <-ctx.Done():
								return status.FromContextError(ctx.Err()).Err()
							case <-gate:
							}
							want = terminalComplete
						}
						err := invoke(metadata.AppendToOutgoingContext(ctx, "authorization", "fixture"), method, in, out, cc, opts...)
						if err != nil || out.(*pb.ObserveTerminalCloseResponse).GetState() != want || poll > 2 {
							t.Errorf("%s observation %d: %v %v; want %v", l.options.Host, poll, out, err, want)
							return status.Error(codes.FailedPrecondition, "unexpected close observation")
						}
						return nil
					}))
				}
				req := resumeRequest(s, destination)
				req.Requester = l.controlIdentity()
				callCtx, stop := context.WithCancel(ctx)
				done := make(chan result, 1)
				exited := make(chan struct{})
				go func() {
					defer close(exited)
					r, err := client.LifecycleResume(callCtx, req)
					done <- result{r, err}
				}()
				t.Cleanup(func() { stop(); proceed(); <-exited })
				return waiter{parked, proceed, stop, done}
			}
			first, second := start(b), start(c)
			for _, w := range []waiter{first, second} {
				select {
				case <-w.parked:
				case got := <-w.result:
					t.Fatalf("resume returned before waiting on the close: %v %v", got.reply, got.err)
				case <-ctx.Done():
					t.Fatal(ctx.Err())
				}
			}
			assertNoParticipation := func(s *Server) {
				t.Helper()
				l := s.coexistence
				if _, err := os.Stat(resumeJournal(l, old.Conversation)); !os.IsNotExist(err) {
					t.Fatalf("%s journal stat: %v", l.options.Host, err)
				}
				l.mu.Lock()
				incoming := len(l.incoming)
				l.mu.Unlock()
				l.recoveryOffersMu.Lock()
				offers := len(l.recoveryOffers)
				l.recoveryOffersMu.Unlock()
				if incoming != 0 || offers != 0 {
					t.Fatalf("%s: %d incoming acceptances, %d recovery offers", l.options.Host, incoming, offers)
				}
			}
			if mode == "cancel-one" {
				first.cancel()
				if got := <-first.result; got.reply != nil || status.Code(got.err) != codes.Canceled {
					t.Fatalf("canceled waiter: %v %v", got.reply, got.err)
				}
				// Join the canceled handler's per-conversation gate, not just its client call.
				release, err := b.coexistence.enterResume(ctx, old.Conversation)
				if err != nil {
					t.Fatal(err)
				}
				release()
				assertNoParticipation(b)
			}
			h.durable(t, "owned", old.Host, old.Epoch)
			if cleanups.Load() != 0 {
				t.Fatal("close ran cleanup before admitted work finished")
			}
			if err := ticket.Complete(); err != nil {
				t.Fatal(err)
			}
			completed = true
			phase1Wait(t, ctx, cleaned, "terminal cleanup")
			a.coexistence.mu.Lock()
			a.coexistence.mu.Unlock()
			h.durable(t, "released", old.Host, old.Epoch)

			ready := func(w waiter, host string) broker.Owner {
				t.Helper()
				w.proceed()
				got := <-w.result
				o := got.reply.GetOwner()
				if got.err != nil || !got.reply.GetReady() || !got.reply.GetCurrentOwner() || got.reply.GetPending() || got.reply.GetOperationId() != "" || o.GetHost() != host || o.GetConversation() != old.Conversation || o.GetEpoch() == "" || o.GetEpoch() == old.Epoch {
					t.Fatalf("%s ordinary resume: %v %v", host, got.reply, got.err)
				}
				return broker.Owner{Host: o.Host, Conversation: o.Conversation, Epoch: o.Epoch}
			}
			conflict := func(w waiter) {
				t.Helper()
				w.proceed()
				got := <-w.result
				if got.reply != nil || !strings.Contains(status.Convert(got.err).Message(), "lock contention") {
					t.Fatalf("loser did not return an ownership conflict: %v %v", got.reply, got.err)
				}
			}
			var winner broker.Owner
			switch mode {
			case "loser":
				winner = ready(first, "B")
				conflict(second)
			case "cancel-one":
				winner = ready(second, "C")
			case "source-aba":
				winner, err = a.Retain(ctx, old.Conversation)
				if err != nil || winner.Host != old.Host || winner.Epoch == "" || winner.Epoch == old.Epoch {
					t.Fatalf("source reacquire: %+v %v", winner, err)
				}
				fresh, err := source.ObserveTerminalClose(ctx, &pb.ObserveTerminalCloseRequest{Target: a.coexistence.controlIdentity(), Owner: wireOwner(winner)})
				if err != nil || fresh.GetState() != terminalNoEvidence {
					t.Fatalf("new epoch inherited old close evidence: %v %v", fresh, err)
				}
				conflict(first)
				conflict(second)
			}
			h.durable(t, "owned", winner.Host, winner.Epoch)
			assertNoParticipation(b)
			assertNoParticipation(c)
			if n := cleanups.Load(); n != 1 {
				t.Fatalf("terminal cleanup ran %d times", n)
			}
		})
	}
}
