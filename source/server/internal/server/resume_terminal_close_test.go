package server

import (
	"context"
	"os"
	"sync/atomic"
	"testing"
	"time"

	"cercano/source/server/internal/broker"
	pb "cercano/source/server/pkg/proto"
	"google.golang.org/genproto/googleapis/rpc/errdetails"
	"google.golang.org/grpc"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/credentials/insecure"
	"google.golang.org/grpc/metadata"
	"google.golang.org/grpc/status"
	"google.golang.org/protobuf/proto"
)

// closeTerminal constructs exact terminal-attachment metadata; add the same
// disposable control credential used by the observation and resume RPCs.
type credentialedRelease struct{ pb.AgentClient }

func (c credentialedRelease) LifecycleRelease(ctx context.Context, r *pb.LifecycleControlRequest, opts ...grpc.CallOption) (*pb.LifecycleControlResponse, error) {
	return c.AgentClient.LifecycleRelease(metadata.AppendToOutgoingContext(ctx, "authorization", "fixture"), r, opts...)
}

func TestResumeTerminalCloseOverlap(t *testing.T) {
	for _, mode := range []string{"complete", "cancel", "timeout", "stuck-recovery", "competitor", "lost", "unsupported", "rpc-timeout", "became-blocked"} {
		t.Run(mode, func(t *testing.T) {
			h := newPhase1CloseHarness(t)
			h.serve(t)
			cleanup, release := phase1Barrier()
			entered := make(chan struct{})
			h.a.coexistence.options.Cleanup = func(context.Context, broker.Owner) error { close(entered); <-cleanup; return nil }
			_, ticket, err := h.a.BeginRetainedWork(h.ctx, h.old, broker.PersistenceWork)
			if err != nil {
				t.Fatal(err)
			}
			observed := make(chan struct{}, 8)
			authorize := func(ctx context.Context) error {
				m, _ := metadata.FromIncomingContext(ctx)
				if v := m.Get("authorization"); len(v) != 1 || v[0] != "fixture" {
					return status.Error(codes.Unauthenticated, "fixture credential required")
				}
				method, _ := grpc.Method(ctx)
				if method == pb.Agent_ObserveTerminalClose_FullMethodName {
					select {
					case observed <- struct{}{}:
					default:
					}
				}
				return nil
			}
			h.a.coexistence.options.ControlAuthorize = authorize
			h.b.coexistence.options.ControlAuthorize = authorize
			h.b.coexistence.resumeJournalSync = func(f *os.File) error {
				t.Error("unexpected resume journal publication")
				return f.Sync()
			}
			var polls atomic.Int32
			secondPoll := make(chan struct{})
			h.b.coexistence.options.ControlDial = func(ctx context.Context, endpoint string, id *pb.LifecycleIdentity) (*grpc.ClientConn, error) {
				if id.Host != h.old.Host {
					return nil, status.Error(codes.PermissionDenied, "wrong source")
				}
				return grpc.NewClient(endpoint, grpc.WithTransportCredentials(insecure.NewCredentials()), grpc.WithUnaryInterceptor(func(ctx context.Context, m string, in, out any, cc *grpc.ClientConn, invoke grpc.UnaryInvoker, opts ...grpc.CallOption) error {
					if m == pb.Agent_ObserveTerminalClose_FullMethodName && polls.Add(1) == 2 {
						close(secondPoll)
						switch mode {
						case "became-blocked":
							out.(*pb.ObserveTerminalCloseResponse).State = terminalBlocked
							return nil
						case "lost":
							out.(*pb.ObserveTerminalCloseResponse).State = terminalNoEvidence
							return nil
						case "unsupported":
							return status.Error(codes.Unimplemented, "fixture old peer")
						case "rpc-timeout":
							return status.Error(codes.DeadlineExceeded, "fixture observation timeout")
						case "cancel":
							<-ctx.Done()
							return ctx.Err()
						}
					}
					if m != pb.Agent_ObserveTerminalClose_FullMethodName {
						t.Errorf("unexpected source method %s", m)
						return status.Error(codes.FailedPrecondition, "unexpected source mutation")
					}
					err := invoke(metadata.AppendToOutgoingContext(ctx, "authorization", "fixture"), m, in, out, cc, opts...)
					// Hold the second successful pending observation until the wait
					// expires. Otherwise the deadline can race the next RPC, which
					// correctly returns a bare error (covered by rpc-timeout).
					if err == nil && polls.Load() == 2 && (mode == "timeout" || mode == "stuck-recovery") && out.(*pb.ObserveTerminalCloseResponse).GetState() == terminalPending {
						<-ctx.Done()
					}
					return err
				}))
			}
			h.request.Requester = h.b.coexistence.controlIdentity()
			p := &containedFixture{beforeStop: func() { t.Error("terminal close attempted to stop the source") }}
			opts := &h.b.coexistence.options
			opts.RecoverySource = p
			opts.RecoverySelection = func(context.Context, string) (*pb.LifecycleRecoverySelection, error) {
				t.Error("terminal close attempted recovery discovery")
				return nil, status.Error(codes.Internal, "unexpected discovery")
			}
			switch mode {
			case "timeout":
				opts.RecoverySource = nil
			case "stuck-recovery":
				// h.serve configured the loopback source resolver for both resume and recovery.
				opts.RecoverySelection = func(context.Context, string) (*pb.LifecycleRecoverySelection, error) {
					return &pb.LifecycleRecoverySelection{Identity: h.b.coexistence.controlIdentity(), Endpoint: h.request.DestinationEndpoint, TokenFile: "fixture-token"}, nil
				}
			}
			h.ctx = metadata.AppendToOutgoingContext(h.ctx, "authorization", "fixture")
			h.source = credentialedRelease{h.source}
			h.closeTerminal(t)
			finished := false
			defer func() {
				release()
				if !finished {
					_ = ticket.Complete()
				}
				phase1Wait(t, h.ctx, entered, "cleanup before fixture teardown")
				h.a.coexistence.mu.Lock()
				h.a.coexistence.mu.Unlock()
			}()
			ctx, cancel := context.WithCancel(h.ctx)
			defer cancel()
			type outcome struct {
				r *pb.LifecycleControlResponse
				e error
			}
			done := make(chan outcome, 1)
			started := time.Now()
			go func() { r, e := h.dest.LifecycleResume(ctx, h.request); done <- outcome{r, e} }()
			select {
			case <-observed:
			case v := <-done:
				t.Fatalf("resume returned before observing close: destination=%s err=%v code=%s response=%v polls=%d", h.request.GetDestinationEndpoint(), v.e, status.Code(v.e), v.r, polls.Load())
			case <-ctx.Done():
				t.Fatal(ctx.Err())
			}
			if mode == "cancel" {
				phase1Wait(t, ctx, secondPoll, "second observation")
				other := resumeRequest(h.b, h.request.DestinationEndpoint)
				other.Owner.Conversation = "other"
				other.Requester = h.request.Requester
				if r, e := h.dest.LifecycleResume(ctx, other); e != nil || !r.GetReady() {
					t.Fatalf("unrelated resume: %v %v", r, e)
				}
				cancel()
			}
			wantOffers := 0
			if mode == "stuck-recovery" {
				wantOffers = 1
				v := <-done
				if elapsed := time.Since(started); elapsed < 5*time.Second {
					t.Errorf("resume returned after %v, before the five-second pending-close wait", elapsed)
				}
				offer := v.r.GetOriginalRecovery()
				wantOwner := wireOwner(h.old)
				if v.e != nil || !v.r.GetConfirmationRequired() || v.r.GetReady() || offer.GetChallenge() == "" ||
					!proto.Equal(v.r.GetOwner(), wantOwner) || !proto.Equal(offer.GetOperation().GetOwner(), wantOwner) {
					t.Errorf("expected confirmation offer for %v: response=%v err=%v", wantOwner, v.r, v.e)
				}
				h.durable(t, "owned", h.old.Host, h.old.Epoch)
			} else if mode != "complete" && mode != "competitor" {
				v := <-done
				want := codes.FailedPrecondition
				if mode == "cancel" {
					want = codes.Canceled
				}
				if mode == "timeout" || mode == "rpc-timeout" {
					want = codes.DeadlineExceeded
				}
				if status.Code(v.e) != want || v.r != nil {
					t.Fatalf("unexpected wait outcome: %+v", v)
				}
				st := status.Convert(v.e)
				details := st.Details()
				if mode == "timeout" {
					if len(details) != 1 {
						t.Fatalf("expected one pending-close detail: %v", st.Proto())
					}
					info, ok := details[0].(*errdetails.ErrorInfo)
					if !ok || info.GetDomain() != "ownership.cercano.ai" || info.GetReason() != "TERMINAL_CLOSE_PENDING" || len(info.GetMetadata()) != 0 {
						t.Fatalf("unexpected pending-close detail: %v", details[0])
					}
				} else if len(details) != 0 {
					t.Fatalf("unexpected detail for %s: %v", mode, st.Proto())
				}
				h.durable(t, "owned", h.old.Host, h.old.Epoch)
			} else {
				if err := ticket.Complete(); err != nil {
					t.Fatal(err)
				}
				finished = true
				phase1Wait(t, h.ctx, entered, "cleanup")
				select {
				case v := <-done:
					t.Fatalf("early result: %v", v)
				case <-time.After(120 * time.Millisecond):
				}
				if mode == "competitor" {
					opts := h.b.coexistence.options
					opts.Host = "competitor"
					c, err := NewCoexistenceServer(h.ctx, opts)
					if err != nil {
						t.Fatal(err)
					}
					defer c.coexistence.store.Close()
					if _, err = c.Retain(h.ctx, h.old.Conversation); err != nil {
						t.Fatal(err)
					}
					defer c.coexistence.owners[h.old.Conversation].Close()
				}
				release()
				v := <-done
				if mode == "complete" {
					if v.e != nil || !v.r.GetReady() || v.r.GetOwner().GetEpoch() == h.old.Epoch || v.r.GetOperationId() != "" {
						t.Fatalf("ordinary acquire: %+v", v)
					}
					h.resume(t, false)
				} else if v.e == nil || v.r != nil {
					t.Fatalf("stole competitor: %+v", v)
				}
			}
			if _, err := os.Stat(resumeJournal(h.b.coexistence, h.old.Conversation)); !os.IsNotExist(err) {
				t.Fatalf("journal: %v", err)
			}
			l := h.b.coexistence
			l.recoveryOffersMu.Lock()
			offers := len(l.recoveryOffers)
			l.recoveryOffersMu.Unlock()
			if offers != wantOffers {
				t.Errorf("recovery offers: got %d, want %d", offers, wantOffers)
			}
			if p.stop != 0 {
				t.Errorf("source stopped %d times without confirmation", p.stop)
			}
			l.mu.Lock()
			defer l.mu.Unlock()
			if len(l.incoming) != 0 {
				t.Fatal("leaked acceptance")
			}
		})
	}
}

// Protocol boundaries at the read-only RPC; neither a blocked observation nor
// a future enum may promote an otherwise terminal refusal to stop eligibility.
func TestResumeCloseObservationPolicy(t *testing.T) {
	for _, mode := range []string{"old-peer", "blocked", "unknown"} {
		t.Run(mode, func(t *testing.T) {
			a, b, _ := lifecycleFixture(t)
			ctx := context.Background()
			_, sourceEndpoint := serveCutoverFixture(t, a)
			bc, endpoint := serveCutoverFixture(t, b)
			if _, err := a.Retain(ctx, "chat"); err != nil {
				t.Fatal(err)
			}
			setResumeSource(b, a, sourceEndpoint)
			l := b.coexistence
			l.options.RecoverySource = &containedFixture{}
			l.options.RecoverySelection = func(context.Context, string) (*pb.LifecycleRecoverySelection, error) {
				t.Error("unexpected recovery discovery")
				return nil, status.Error(codes.Internal, "unexpected discovery")
			}
			l.options.ControlDial = func(ctx context.Context, endpoint string, id *pb.LifecycleIdentity) (*grpc.ClientConn, error) {
				return grpc.NewClient(endpoint, grpc.WithTransportCredentials(insecure.NewCredentials()), grpc.WithUnaryInterceptor(func(ctx context.Context, method string, in, out any, cc *grpc.ClientConn, invoke grpc.UnaryInvoker, opts ...grpc.CallOption) error {
					if method == pb.Agent_ObserveTerminalClose_FullMethodName {
						switch mode {
						case "old-peer":
							return status.Error(codes.Unimplemented, "unsupported")
						case "blocked":
							out.(*pb.ObserveTerminalCloseResponse).State = terminalBlocked
						default:
							out.(*pb.ObserveTerminalCloseResponse).State = 99
						}
						return nil
					}
					if mode == "blocked" {
						return status.Error(codes.FailedPrecondition, "unclassified refusal")
					}
					return invoke(ctx, method, in, out, cc, opts...)
				}))
			}
			req := resumeRequest(b, endpoint)
			req.Requester = l.controlIdentity()
			got, err := bc.LifecycleResume(ctx, req)
			_, journalErr := os.Stat(resumeJournal(l, "chat"))
			switch mode {
			case "old-peer":
				if err != nil || !got.GetReady() || got.GetOperationId() == "" {
					t.Fatalf("compatibility: %v %v", got, err)
				}
			case "unknown":
				if status.Code(err) != codes.FailedPrecondition || !os.IsNotExist(journalErr) {
					t.Fatalf("unknown state: %v journal %v", err, journalErr)
				}
			case "blocked":
				if status.Convert(err).Message() != "unclassified refusal" || journalErr != nil {
					t.Fatalf("blocked classifier: %v journal %v", err, journalErr)
				}
			}
		})
	}
}
