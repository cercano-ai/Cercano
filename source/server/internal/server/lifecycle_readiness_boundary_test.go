package server

import (
	"context"
	"testing"

	"cercano/source/server/internal/conversation"
	pb "cercano/source/server/pkg/proto"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
)

func TestRecoveryReceiptRequiresCurrentCapability(t *testing.T) {
	for _, mode := range []string{"closed-admission", "closed-capability", "released-row", "different-capability"} {
		t.Run(mode, func(t *testing.T) {
			ctx := reproLoopbackContext()
			a, b, _ := lifecycleFixture(t)
			l := b.coexistence
			l.options.ControlAuthorize = func(context.Context) error { return nil }
			l.options.RecoveryGuard = func(context.Context, string) (func(), error) { return func() {}, nil }
			source, err := a.Retain(ctx, "chat")
			if err != nil {
				t.Fatal(err)
			}
			if err = a.coexistence.owners["chat"].Close(); err != nil {
				t.Fatal(err)
			}
			req := &pb.LifecycleRecoverRequest{Target: l.controlIdentity(), Conversation: "chat", ExpectedOwner: wireOwner(source), Confirm: true}
			response, err := b.LifecycleRecover(ctx, req)
			if err != nil {
				t.Fatal(err)
			}
			cap := l.owners["chat"]
			switch mode {
			case "closed-admission":
				_, err = l.admission.CloseOwner(ownerOf(cap), nil)
			case "closed-capability":
				err = cap.Close()
			case "released-row":
				err = cap.Release(ctx)
			case "different-capability":
				_, err = b.Retain(ctx, "other")
				l.owners["chat"] = l.owners["other"]
				defer func() { l.owners["chat"] = cap }()
			}
			if err != nil {
				t.Fatal(err)
			}
			before, err := conversation.ReadOwnership(ctx, l.store, "chat")
			if err != nil || before.Epoch != response.GetOwner().GetEpoch() {
				t.Fatal(before, err)
			}
			got, err := b.LifecycleRecover(ctx, req)
			if status.Code(err) != codes.FailedPrecondition || got != nil {
				t.Errorf("receipt without current authority: %v %v", got, err)
			}
			after, err := conversation.ReadOwnership(ctx, l.store, "chat")
			if err != nil || after != before {
				t.Fatal(after, err)
			}
		})
	}
}

func TestResumeRefusesLaunchFields(t *testing.T) {
	for _, tc := range []struct{ operation, action string }{{"unused", ""}, {"", "abort"}, {"unused", "deliver"}, {"unused", "abort"}} {
		t.Run(tc.operation+"-"+tc.action, func(t *testing.T) {
			s, _, _ := lifecycleFixture(t)
			l := s.coexistence
			l.options.ControlAuthorize = func(context.Context) error { return nil }
			// No launch receipt or actionable operation exists in this fixture.
			got, err := s.LifecycleResume(reproLoopbackContext(), &pb.LifecycleControlRequest{Target: l.controlIdentity(), Owner: &pb.LifecycleOwner{Conversation: "chat"}, LaunchAction: tc.action, LaunchOperation: tc.operation})
			if status.Code(err) != codes.InvalidArgument || got != nil || l.launches != nil || len(l.owners) != 0 {
				t.Fatalf("expected refusal before launch dispatch: %v %v", got, err)
			}
		})
	}
}

func TestResumeRefusesClosedCapability(t *testing.T) {
	ctx := reproLoopbackContext()
	s, _, _ := lifecycleFixture(t)
	l := s.coexistence
	l.options.ControlAuthorize = func(context.Context) error { return nil }
	owner, err := s.Retain(ctx, "chat")
	if err != nil {
		t.Fatal(err)
	}
	if err = l.owners["chat"].Close(); err != nil {
		t.Fatal(err)
	}
	got, err := s.LifecycleResume(ctx, &pb.LifecycleControlRequest{Target: l.controlIdentity(), Owner: wireOwner(owner)})
	if err == nil || got.GetReady() || got.GetCurrentOwner() {
		t.Fatalf("closed capability: %v %v", got, err)
	}
}
