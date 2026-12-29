package server

import (
	"context"
	"encoding/json"
	"errors"
	"os"
	"testing"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	pb "cercano/source/server/pkg/proto"
	"google.golang.org/grpc"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
	"google.golang.org/protobuf/proto"
)

// Homebrew and non-macOS hosts can be live yet impossible to inspect or stop.
type refusedContainment struct {
	containedFixture
	prepares int
}

func (p *refusedContainment) Prepare(context.Context, *pb.LifecycleIdentity) (string, error) {
	p.prepares++
	return "", errors.New("host termination unsupported")
}

func TestLookupConversationOwner(t *testing.T) {
	a, b, _ := lifecycleFixture(t)
	serveCutoverFixture(t, a)
	bc, _ := serveCutoverFixture(t, b)
	ctx := t.Context()
	l := b.coexistence
	stop := &refusedContainment{}
	l.options.RecoverySource = stop
	l.options.RecoveryGuard = func(context.Context, string) (func(), error) {
		t.Error("lookup inspected a host process")
		return nil, errors.New("unsupported")
	}
	l.options.ControlDial = func(context.Context, string, *pb.LifecycleIdentity) (*grpc.ClientConn, error) {
		t.Error("lookup contacted the owner")
		return nil, errors.New("unexpected dial")
	}
	resolved := a.coexistence.controlIdentity()
	endpoint := "127.0.0.1:1"
	var resolveErr error
	l.options.RecoveryResolveSource = func(context.Context, string) (*pb.LifecycleIdentity, string, error) {
		return resolved, endpoint, resolveErr
	}
	owner, err := a.Retain(ctx, "chat")
	if err != nil {
		t.Fatal(err)
	}
	ticket, err := a.AdmitRetainedWork(owner, broker.ForegroundWork)
	if err != nil {
		t.Fatal(err)
	}
	before, _ := conversation.ReadOwnership(ctx, l.store, "chat")
	look := func(id string) (*pb.LookupConversationOwnerResponse, error) {
		return bc.LookupConversationOwner(ctx, &pb.LookupConversationOwnerRequest{Target: l.controlIdentity(), ConversationId: id})
	}
	self := l.controlIdentity()
	got, err := look("chat")
	want := &pb.LookupConversationOwnerResponse{Identity: self, State: pb.ConversationOwnerState_CONVERSATION_OWNER_STATE_OWNED, Owner: wireOwner(owner), OwnerIdentity: resolved}
	if err != nil || !proto.Equal(got, want) {
		t.Fatalf("live owner: %v %v", got, err)
	}

	for name, change := range map[string]func(*pb.LifecycleIdentity){
		"host":     func(i *pb.LifecycleIdentity) { i.Host = "other" },
		"store":    func(i *pb.LifecycleIdentity) { i.Store += "x" },
		"contract": func(i *pb.LifecycleIdentity) { i.Contract += "x" },
		"schema":   func(i *pb.LifecycleIdentity) { i.Schema++ },
		"build":    func(i *pb.LifecycleIdentity) { i.Build = "" },
		"endpoint": func(*pb.LifecycleIdentity) { endpoint = "192.0.2.1:1" },
		"record":   func(*pb.LifecycleIdentity) { resolveErr = errors.New("ambiguous peer record") },
	} {
		resolved = a.coexistence.controlIdentity()
		change(resolved)
		if got, err := look("chat"); err == nil {
			t.Errorf("%s mismatch disclosed: %v", name, got)
		}
		endpoint, resolveErr = "127.0.0.1:1", nil
	}

	if _, err := look(""); status.Code(err) != codes.InvalidArgument {
		t.Fatal(err)
	}
	wrong := l.controlIdentity()
	wrong.Build += "x"
	if _, err := bc.LookupConversationOwner(ctx, &pb.LookupConversationOwnerRequest{Target: wrong, ConversationId: "chat"}); status.Code(err) != codes.FailedPrecondition {
		t.Fatal(err)
	}
	l.options.ControlAuthorize = func(context.Context) error { return status.Error(codes.Unauthenticated, "no") }
	if _, err := look("chat"); status.Code(err) != codes.Unauthenticated {
		t.Fatal(err)
	}
	l.options.ControlAuthorize = func(context.Context) error { return nil }

	after, _ := conversation.ReadOwnership(ctx, l.store, "chat")
	if before != after || stop.prepares != 0 || stop.stop != 0 {
		t.Fatalf("lookup had side effects: %+v %+v %+v", before, after, stop)
	}
	if err := ticket.Complete(); err != nil {
		t.Fatalf("lookup disturbed running work: %v", err)
	}

	// Unowned, released, local and reserved chats need no owner record.
	l.options.RecoveryResolveSource = nil
	unowned := &pb.LookupConversationOwnerResponse{Identity: self, State: pb.ConversationOwnerState_CONVERSATION_OWNER_STATE_UNOWNED}
	if got, err := look("new"); err != nil || !proto.Equal(got, unowned) {
		t.Fatal(got, err)
	}
	if _, err := conversation.ReadOwnership(ctx, l.store, "new"); err == nil {
		t.Fatal("lookup acquired an unowned chat")
	}
	local, err := b.Retain(ctx, "local")
	if err != nil {
		t.Fatal(err)
	}
	if got, err := look("local"); err != nil || !proto.Equal(got.OwnerIdentity, self) || !proto.Equal(got.Owner, wireOwner(local)) {
		t.Fatal(got, err)
	}
	if err := b.ReleaseRetained(ctx, local, nil); err != nil {
		t.Fatal(err)
	}
	if got, err := look("local"); err != nil || !proto.Equal(got, unowned) {
		t.Fatal(got, err)
	}
	if err := a.coexistence.owners["chat"].ReserveHandover(ctx, "B", "transfer"); err != nil {
		t.Fatal(err)
	}
	if got, err := look("chat"); err != nil || got.State != pb.ConversationOwnerState_CONVERSATION_OWNER_STATE_RESERVED || got.OwnerIdentity != nil || !proto.Equal(got.Owner, wireOwner(owner)) {
		t.Fatal(got, err)
	}
}

// Without an endpoint Resume may finish a committed transfer, never start one.
func TestResumeWithoutEndpoint(t *testing.T) {
	for _, mode := range []string{"reserved", "restarted", "owned", "journaled-owned", "wrong-reservation"} {
		t.Run(mode, func(t *testing.T) {
			a, b, _ := lifecycleFixture(t)
			serveCutoverFixture(t, a)
			bc, endpoint := serveCutoverFixture(t, b)
			ctx := t.Context()
			old, err := a.Retain(ctx, "chat")
			if err != nil {
				t.Fatal(err)
			}
			source := &resumeSource{Server: a}
			setResumeSource(b, a, serveResumeSource(t, source))
			id := a.coexistence.controlIdentity()
			op := &pb.LifecycleControlRequest{Target: id, Source: id, Destination: b.coexistence.controlIdentity(), DestinationEndpoint: endpoint, Owner: wireOwner(old), HandoverId: "transfer", Receipt: "receipt", Management: true}
			path := resumeJournal(b.coexistence, "chat")
			if mode != "owned" {
				if err := saveResume(path, op); err != nil {
					t.Fatal(err)
				}
			}
			if mode == "reserved" || mode == "restarted" || mode == "wrong-reservation" {
				handover := op.HandoverId
				if mode == "wrong-reservation" {
					handover = "other"
				}
				if err := a.coexistence.owners["chat"].ReserveHandover(ctx, "B", handover); err != nil {
					t.Fatal(err)
				}
			}
			before, _ := conversation.ReadOwnership(ctx, b.coexistence.store, "chat")
			got, err := bc.LifecycleResume(ctx, resumeRequest(b, ""))
			if mode == "reserved" || mode == "restarted" {
				if err != nil || !got.GetReady() || got.GetOwner().GetHost() != "B" || got.GetOperationId() != op.HandoverId {
					t.Fatalf("committed transfer not completed: %v %v", got, err)
				}
				if mode == "restarted" {
					fresh, client, _ := restartResumeFixture(t, b)
					again, err := client.LifecycleResume(ctx, resumeRequest(fresh, ""))
					if err != nil || !again.GetReady() || !proto.Equal(again.Owner, got.Owner) {
						t.Fatalf("claim not restored: %v %v", again, err)
					}
				}
				data, err := os.ReadFile(path)
				var kept pb.LifecycleControlRequest
				if err != nil || json.Unmarshal(data, &kept) != nil || !proto.Equal(&kept, op) {
					t.Fatalf("journal changed: %v %v", &kept, err)
				}
			} else {
				after, _ := conversation.ReadOwnership(ctx, b.coexistence.store, "chat")
				if err == nil || before != after {
					t.Fatalf("started or claimed a transfer: %v %+v", got, after)
				}
			}
			if source.calls != 0 || source.lastForce.Load() != nil || source.observations.Load() != 0 {
				t.Fatal("source contacted")
			}
		})
	}
}
