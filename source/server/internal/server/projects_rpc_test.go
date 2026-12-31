package server

import (
	"context"
	"testing"

	"cercano/source/server/pkg/proto"

	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
)

// A coexistence host without ordinary-generation integration never serves
// project writes or new project chats: every call is refused before any store
// access, and no actor or store can be supplied by the client.
func TestProjectRPCsFailClosedOnCoexistenceHost(t *testing.T) {
	t.Setenv("HOME", t.TempDir())
	t.Setenv("CERCANO_CONVERSATIONS_DB", "")
	a, _, _ := lifecycleFixture(t)
	ctx := context.Background()
	calls := map[string]func() error{
		"snapshot": func() error { _, err := a.GetProjectSnapshot(ctx, &proto.GetProjectSnapshotRequest{}); return err },
		"create": func() error {
			_, err := a.MutateProjects(ctx, &proto.ProjectMutationRequest{ActionId: "x", Change: &proto.ProjectMutationRequest_Create{Create: &proto.ProjectCreate{Name: "Synthetic"}}})
			return err
		},
		"move": func() error {
			_, err := a.MutateProjects(ctx, &proto.ProjectMutationRequest{ActionId: "y", Change: &proto.ProjectMutationRequest_Move{Move: &proto.ProjectMove{ConversationId: "one"}}})
			return err
		},
		"undo": func() error {
			_, err := a.UndoProjectAction(ctx, &proto.UndoProjectActionRequest{ActionId: "u", TargetActionId: "x"})
			return err
		},
		"new chat": func() error {
			_, err := a.CreateProjectChat(ctx, &proto.CreateProjectChatRequest{ActionId: "c", ProjectId: "p", ConversationId: "n", WorkDir: t.TempDir()})
			return err
		},
	}
	for name, call := range calls {
		if err := call(); status.Code(err) == codes.OK {
			t.Fatalf("%s succeeded on an unintegrated coexistence host", name)
		}
	}
	if (&Server{coexistence: a.coexistence}).beginProjectWriteRefuses() == nil {
		t.Fatal("coexistence write admission did not refuse")
	}
}

// beginProjectWriteRefuses reports the admission result for a shared
// (non-target) project write.
func (s *Server) beginProjectWriteRefuses() error {
	_, _, err := s.beginProjectWrite(context.Background(), "")
	return err
}
