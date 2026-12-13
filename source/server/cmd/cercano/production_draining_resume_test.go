package main

import (
	"context"
	"errors"
	"net"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/server"
	"cercano/source/server/pkg/agentclient"
	"cercano/source/server/pkg/devhostauth"
	pb "cercano/source/server/pkg/proto"
	"google.golang.org/grpc"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
	"google.golang.org/protobuf/proto"
)

func TestProductionResumeDuringTerminalDrain(t *testing.T) {
	for _, mode := range []string{"completed-write", "uncertain-write"} {
		t.Run(mode, func(t *testing.T) {
			ctx, cancel := context.WithTimeout(t.Context(), 15*time.Second)
			defer cancel()
			check := func(err error) {
				t.Helper()
				if err != nil {
					t.Fatal(err)
				}
			}
			o, auth := developmentProductionFixture(t)
			start := func(o developmentHostOptions, a *devhostauth.Auth) (*server.Server, launchSelection) {
				t.Helper()
				var selected launchSelection
				s := startOrdinaryGenerationFixture(t, o, a, func(_ *server.Server, _ developmentHostOptions, ep string, _ func()) {
					selected = launchSelection{Endpoint: ep, TokenFile: o.TokenFile, Identity: o.Identity}
				})
				return s, selected
			}
			o.TokenFile = filepath.Join(filepath.Dir(o.State), "token")
			src, source := start(o, auth)
			// Publish a separately instrumented, authenticated peer listener on the SAME
			// ordinary source. Observe real handler replies, not elapsed time or RPC start.
			pending := make(chan struct{}, 1)
			peer := grpc.NewServer(append(auth.ServerOptions(), grpc.ChainUnaryInterceptor(func(ctx context.Context, in any, info *grpc.UnaryServerInfo, next grpc.UnaryHandler) (any, error) {
				switch info.FullMethod {
				case pb.Agent_GetDevelopmentHostIdentity_FullMethodName, pb.Agent_ObserveTerminalClose_FullMethodName:
				default:
					t.Errorf("unexpected peer RPC %s", info.FullMethod)
					return nil, status.Error(codes.PermissionDenied, "unexpected peer mutation")
				}
				out, err := next(ctx, in)
				if r, ok := out.(*pb.ObserveTerminalCloseResponse); ok && err == nil && r.State == pb.TerminalCloseState_TERMINAL_CLOSE_STATE_PENDING {
					select {
					case pending <- struct{}{}:
					default:
					}
				}
				return out, err
			}))...)
			pb.RegisterAgentServer(peer, src)
			lis, err := net.Listen("tcp", "127.0.0.1:0")
			check(err)
			served := make(chan struct{})
			go func() { defer close(served); peer.Serve(lis) }()
			defer func() { peer.Stop(); <-served }()
			dir := filepath.Join(o.State, "hosts")
			check(os.MkdirAll(dir, 0700))
			check(publishDevelopmentRecord(filepath.Join(dir, "source.json"), developmentHostSelection{Endpoint: lis.Addr().String(), TokenFile: o.TokenFile, Identity: o.Identity}))
			d := o
			d.Host = "drain-destination"
			d.Identity = proto.Clone(o.Identity).(*pb.LifecycleIdentity)
			d.Identity.Host = d.Host
			d.TokenFile = filepath.Join(dir, "destination.token")
			check(devhostauth.Create(d.TokenFile))
			da, err := devhostauth.Load(d.Host, d.TokenFile)
			check(err)
			binding := developmentBinding(d)
			d.startupAdmission.bounded = &binding
			dst, destination := start(d, da)
			controls, err := launchControls(ctx, source)
			check(err)
			defer controls.Close()
			dest, err := launchControls(ctx, destination)
			check(err)
			defer dest.Close()
			const id = "ordinary-drain"
			acquired, err := controls.LifecycleAcquire(ctx, &pb.LifecycleControlRequest{Target: o.Identity, Owner: &pb.LifecycleOwner{Conversation: id}})
			check(err)
			dial := func(sel launchSelection, epoch string) *agentclient.Client {
				t.Helper()
				c, e := agentclient.DialAuthenticatedPinnedSession(ctx, agentclient.PinnedSessionIntent{Endpoint: sel.Endpoint, HostInstance: sel.Identity.Host, Build: sel.Identity.Build, Contract: sel.Identity.Contract, SchemaVersion: sel.Identity.Schema, ConversationID: id, OwnershipEpoch: epoch}, sel.TokenFile)
				check(e)
				return c
			}
			old := dial(source, acquired.Owner.Epoch)
			defer old.Close()
			_, err = old.AttachConversation(ctx, id)
			check(err)
			work, ticket, err := src.BeginRetainedWork(ctx, broker.Owner{Conversation: id, Host: o.Host, Epoch: acquired.Owner.Epoch}, broker.PersistenceWork)
			check(err)
			turn := conversation.Turn{ConversationID: id, Role: "user", Content: "last admitted write"}
			if err := old.ReleaseSession(ctx, o.Identity); !errors.Is(err, agentclient.ErrReleasePending) {
				t.Fatalf("release with in-flight write: got %v, want ErrReleasePending", err)
			}
			type result struct {
				r *pb.LifecycleControlResponse
				e error
			}
			done := make(chan result, 1)
			joined := make(chan struct{})
			go func() {
				defer close(joined)
				r, e := dest.LifecycleResume(ctx, &pb.LifecycleControlRequest{Target: d.Identity, Requester: d.Identity, Owner: &pb.LifecycleOwner{Conversation: id}, DestinationEndpoint: destination.Endpoint})
				done <- result{r, e}
			}()
			defer func() { cancel(); <-joined }()
			select {
			case <-pending:
			case got := <-done:
				t.Fatalf("resume before pending observation: %v %v", got.r, got.e)
			case <-ctx.Done():
				t.Fatal(ctx.Err())
			}
			owner := func(host, epoch string) {
				t.Helper()
				v, e := conversation.ReadOwnership(ctx, dst.GenerationStore(), id)
				if e != nil || v.State != "owned" || v.Owner != host || v.Epoch != epoch {
					t.Fatalf("durable owner: %+v %v", v, e)
				}
			}
			owner(o.Host, acquired.Owner.Epoch)
			check(src.GenerationStore().Append(work, turn))
			if mode == "uncertain-write" {
				check(ticket.PersistenceFailed())
				if !errors.Is(ticket.Complete(), broker.ErrAdmissionBusy) {
					t.Fatal("uncertain persistence did not block completion")
				}
				got := <-done
				if got.r != nil || status.Code(got.e) != codes.FailedPrecondition || !strings.Contains(got.e.Error(), "pending terminal close is now blocked") {
					t.Fatalf("expected blocked, not recovery: %v %v", got.r, got.e)
				}
				owner(o.Host, acquired.Owner.Epoch)
				// Reconcile our simulated lost acknowledgment before permitting teardown.
				turns, e := src.GenerationStore().GetTurns(ctx, id)
				check(e)
				if len(turns) != 1 || turns[0].Content != turn.Content {
					t.Fatal("cannot reconcile write")
				}
				check(ticket.ResolvePersistence())
				check(ticket.Complete())
				for {
					r, e := controls.ObserveTerminalClose(ctx, &pb.ObserveTerminalCloseRequest{Target: o.Identity, Owner: acquired.Owner})
					check(e)
					if r.State == pb.TerminalCloseState_TERMINAL_CLOSE_STATE_COMPLETE {
						break
					}
					time.Sleep(time.Millisecond)
				}
				return
			}
			check(ticket.Complete())
			got := <-done
			check(got.e)
			r := got.r
			epoch := r.GetOwner().GetEpoch()
			if !r.GetReady() || !r.GetCurrentOwner() || r.GetOwner().GetConversation() != id || r.GetOwner().GetHost() != d.Host || epoch == "" || epoch == acquired.Owner.Epoch || r.Pending || r.ConfirmationRequired || r.OriginalRecovery != nil || r.OperationId != "" || r.Receipt != "" {
				t.Fatalf("not ordinary fresh acquisition: %v", r)
			}
			owner(d.Host, epoch)
			fresh := dial(destination, epoch)
			defer fresh.Close()
			_, err = fresh.AttachConversation(ctx, id)
			check(err)
			check(fresh.RenameConversation(ctx, id, "fresh binding"))
			if e := old.RenameConversation(ctx, id, "stale binding"); status.Convert(e).Message() != broker.ErrAdmissionBusy.Error() {
				t.Fatalf("expected stale binding refusal: %v", e)
			}
			list, err := fresh.ListConversations(ctx, "", 0)
			check(err)
			if len(list) != 1 || list[0].ID != id || list[0].Title != "fresh binding" {
				t.Fatalf("stale rename changed durable title: %+v", list)
			}
			turns, err := fresh.ResumeConversation(ctx, id)
			check(err)
			if len(turns) != 1 || turns[0].ConversationID != id || turns[0].Content != turn.Content || turns[0].Role != turn.Role {
				t.Fatalf("restored transcript: %+v", turns)
			}
			check(fresh.ReleaseSession(ctx, d.Identity))
		})
	}
}
