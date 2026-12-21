package server

import (
	"context"
	"testing"

	"cercano/source/server/internal/chatroute"
	"cercano/source/server/internal/hostsvc/providers"
	"cercano/source/server/internal/inference"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/metadata"
	"google.golang.org/grpc/status"
)

type modelTestResolver struct {
	providers.ComposableResolver
	duringValidation func()
}

func (r modelTestResolver) ResolveChatRoute(context.Context, chatroute.Route) (inference.Provider, error) {
	if r.duringValidation != nil {
		r.duringValidation()
	}
	return nil, nil
}
func TestOwnedSessionModelTakeover(t *testing.T) {
	s, o := preparedTerminalOwner(t)
	bind := func(id string) context.Context {
		return metadata.NewIncomingContext(context.Background(), metadata.Pairs("cercano-host-instance", o.Host, "cercano-conversation-id", o.Conversation, "cercano-ownership-epoch", o.Epoch, "cercano-terminal-attachment", id))
	}
	old, current := bind("old"), bind("new")
	set := &proto.SessionModelRequest{ConversationId: o.Conversation, Action: "set", Profile: "test", Model: "first"}
	clear := &proto.SessionModelRequest{ConversationId: o.Conversation, Action: "clear"}
	check := func(ctx context.Context, req *proto.SessionModelRequest, want codes.Code) {
		t.Helper()
		_, err := s.ChangeOwnedSessionModel(ctx, req)
		if status.Code(err) != want {
			t.Fatalf("%s: got %v want %s", req.Action, err, want)
		}
	}
	check(old, set, codes.PermissionDenied)
	_, a, _, err := s.BeginTerminalStream(old, o.Conversation, 0)
	if err != nil {
		t.Fatal(err)
	}
	defer a.Detach()
	check(current, clear, codes.PermissionDenied)
	check(old, &proto.SessionModelRequest{ConversationId: "other", Action: "clear"}, codes.InvalidArgument)
	s.providerSvc = modelTestResolver{ComposableResolver: s.providerSvc}
	check(old, set, codes.OK)
	s.providerSvc = modelTestResolver{s.providerSvc, func() {
		md, _ := metadata.FromIncomingContext(current)
		md.Set("cercano-takeover-terminal", "old")
		_, b, _, err := s.BeginTerminalStream(metadata.NewIncomingContext(current, md), o.Conversation, 0)
		if err != nil {
			t.Fatal(err)
		}
		t.Cleanup(b.Detach)
	}}
	set.Model = "second"
	check(old, set, codes.PermissionDenied)
	check(old, clear, codes.PermissionDenied)
	check(old, &proto.SessionModelRequest{ConversationId: o.Conversation, Action: "tier", Model: "premium"}, codes.PermissionDenied)
	store := s.persistSvc.Store().(chatroute.Store)
	got, err := store.ChatRoute(current, o.Conversation)
	if err != nil || got == nil || got.Model != "first" {
		t.Fatalf("route after takeover: %v %v", got, err)
	}
	check(current, clear, codes.OK)
	if got, err := store.ChatRoute(current, o.Conversation); err != nil || got != nil {
		t.Fatalf("route after clear: %v %v", got, err)
	}
}
