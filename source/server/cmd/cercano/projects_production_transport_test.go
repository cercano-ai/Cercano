package main

import (
	"context"
	"path/filepath"
	"testing"
	"time"

	"cercano/source/server/internal/server"
	"cercano/source/server/pkg/agentclient"
	"cercano/source/server/pkg/devhostauth"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/credentials/insecure"
	"google.golang.org/grpc/metadata"
	"google.golang.org/grpc/status"
)

// Project RPCs over the real ordinary-generation host transport (the pinned
// desktop production path): disposable state, synthetic chats, loopback only.
func TestProjectRPCsOverProductionGenerationTransport(t *testing.T) {
	startOrdinaryGenerationObserved(t, func(s *server.Server, o developmentHostOptions, endpoint string, stop func()) {
		ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
		defer cancel()
		create := &proto.ProjectMutationRequest{ActionId: "act-create", Change: &proto.ProjectMutationRequest_Create{Create: &proto.ProjectCreate{Name: "Synthetic"}}}

		// Unauthorized: no host token.
		bare, err := grpc.NewClient(endpoint, grpc.WithTransportCredentials(insecure.NewCredentials()))
		if err != nil {
			t.Fatal(err)
		}
		defer bare.Close()
		anon := proto.NewAgentClient(bare)
		if _, err := anon.GetProjectSnapshot(ctx, &proto.GetProjectSnapshotRequest{}); status.Code(err) != codes.Unauthenticated {
			t.Fatalf("unauthenticated snapshot: %v", err)
		}
		if _, err := anon.MutateProjects(ctx, create); status.Code(err) != codes.Unauthenticated {
			t.Fatalf("unauthenticated mutate: %v", err)
		}
		if _, err := anon.CreateProjectChat(ctx, &proto.CreateProjectChatRequest{ActionId: "a", ProjectId: "p", ConversationId: "synthetic-anon"}); status.Code(err) != codes.Unauthenticated {
			t.Fatalf("unauthenticated new chat: %v", err)
		}

		// Wrong token for the same host.
		wrongPath := filepath.Join(t.TempDir(), "wrong-token")
		if err := devhostauth.Create(wrongPath); err != nil {
			t.Fatal(err)
		}
		wrong, err := devhostauth.Load(o.Host, wrongPath)
		if err != nil {
			t.Fatal(err)
		}
		wconn, err := grpc.NewClient(endpoint, append([]grpc.DialOption{grpc.WithTransportCredentials(insecure.NewCredentials())}, wrong.DialOptions()...)...)
		if err != nil {
			t.Fatal(err)
		}
		defer wconn.Close()
		if _, err := proto.NewAgentClient(wconn).GetProjectSnapshot(ctx, &proto.GetProjectSnapshotRequest{}); status.Code(err) != codes.Unauthenticated {
			t.Fatalf("wrong-token snapshot: %v", err)
		}
		if _, err := proto.NewAgentClient(wconn).MutateProjects(ctx, create); status.Code(err) != codes.Unauthenticated {
			t.Fatalf("wrong-token mutate: %v", err)
		}

		// Authorized host token, no terminal binding: reads only.
		token := filepath.Join(filepath.Dir(o.State), "token")
		auth, err := devhostauth.Load(o.Host, token)
		if err != nil {
			t.Fatal(err)
		}
		conn, err := grpc.NewClient(endpoint, append([]grpc.DialOption{grpc.WithTransportCredentials(insecure.NewCredentials())}, auth.DialOptions()...)...)
		if err != nil {
			t.Fatal(err)
		}
		defer conn.Close()
		authed := proto.NewAgentClient(conn)
		if _, err := authed.GetProjectSnapshot(ctx, &proto.GetProjectSnapshotRequest{}); err != nil {
			t.Fatalf("authorized unbound snapshot: %v", err)
		}
		if _, err := authed.MutateProjects(ctx, create); err == nil {
			t.Errorf("unbound create admitted")
		}
		acquire := func(id string) *proto.LifecycleOwner {
			r, err := authed.LifecycleAcquire(ctx, &proto.LifecycleControlRequest{Target: o.Identity, Owner: &proto.LifecycleOwner{Conversation: id}})
			if err != nil {
				t.Fatalf("acquire %s: %v", id, err)
			}
			return r.GetOwner()
		}
		owner := func(id string) (proto.ConversationOwnerState, string) {
			r, err := authed.LookupConversationOwner(ctx, &proto.LookupConversationOwnerRequest{Target: o.Identity, ConversationId: id})
			if err != nil {
				t.Fatalf("lookup %s: %v", id, err)
			}
			return r.GetState(), r.GetOwner().GetEpoch()
		}
		convo := func(id string) *proto.Conversation {
			c, err := authed.GetConversation(ctx, &proto.GetConversationRequest{ConversationId: id})
			if err != nil {
				t.Fatalf("get %s: %v", id, err)
			}
			return c
		}

		mainOwner := acquire("synthetic-projects")
		other, third := acquire("synthetic-other"), acquire("synthetic-third")
		otherBefore, thirdBefore := convo("synthetic-other"), convo("synthetic-third")

		// Authenticated, but not an exact attached terminal.
		bound := func(conversation, epoch, terminal string) context.Context {
			return metadata.AppendToOutgoingContext(ctx, "cercano-host-instance", o.Host, "cercano-conversation-id", conversation, "cercano-ownership-epoch", epoch, "cercano-terminal-attachment", terminal)
		}
		if _, err := authed.MutateProjects(bound("synthetic-other", other.GetEpoch(), "never-attached"), create); err == nil {
			t.Errorf("unattached terminal binding admitted")
		}
		if _, err := authed.MutateProjects(bound("synthetic-projects", "stale-epoch", "never-attached"), create); err == nil {
			t.Errorf("wrong-epoch binding admitted")
		}
		if _, err := authed.UndoProjectAction(bound("synthetic-other", other.GetEpoch(), "never-attached"), &proto.UndoProjectActionRequest{ActionId: "act-forged-undo"}); err == nil {
			t.Errorf("unattached binding undo admitted")
		}
		if _, err := authed.CreateProjectChat(bound("synthetic-other", other.GetEpoch(), "never-attached"), &proto.CreateProjectChatRequest{ActionId: "act-forged-chat", ProjectId: "p", ConversationId: "synthetic-forged", WorkDir: t.TempDir()}); err == nil {
			t.Errorf("unattached binding created a chat")
		}
		if st, _ := owner("synthetic-forged"); st != proto.ConversationOwnerState_CONVERSATION_OWNER_STATE_UNOWNED {
			t.Errorf("refused create leaked ownership: %v", st)
		}

		// Authorized pinned session with its terminal attached (the desktop path).
		pinned, err := agentclient.DialAuthenticatedPinnedSession(ctx, agentclient.PinnedSessionIntent{Endpoint: endpoint, HostInstance: o.Host, Build: o.Identity.Build, Contract: o.Identity.Contract, SchemaVersion: o.Identity.Schema, ConversationID: "synthetic-projects", OwnershipEpoch: mainOwner.GetEpoch()}, token)
		if err != nil {
			t.Fatal(err)
		}
		defer pinned.Close()
		if _, err := pinned.AttachConversation(ctx, "synthetic-projects"); err != nil {
			t.Fatal(err)
		}
		psnap, err := pinned.GetProjectSnapshot(ctx)
		if err != nil {
			t.Fatalf("pinned snapshot: %v", err)
		}
		res, err := pinned.MutateProjects(ctx, &proto.ProjectMutationRequest{ActionId: "act-pinned-create", ExpectedRevision: psnap.GetRevision(), Change: create.Change})
		if err != nil {
			t.Fatalf("pinned create: %v", err)
		}
		project, rev := res.GetResult().GetProjectId(), res.GetSnapshot().GetRevision()
		filed := func(snap *proto.ProjectSnapshot, id string) string {
			for _, m := range snap.GetMemberships() {
				if m.GetConversationId() == id {
					return m.GetProjectId()
				}
			}
			return ""
		}

		// Cross-chat filing: move, batch, Undo, delete, Undo.
		moved, err := pinned.MoveConversationToProject(ctx, "act-move", rev, "synthetic-other", project)
		if err != nil {
			t.Fatalf("cross-chat filing: %v", err)
		}
		if filed(moved.GetSnapshot(), "synthetic-other") != project {
			t.Errorf("move not filed: %v", moved.GetSnapshot())
		}
		batch, err := pinned.MutateProjects(ctx, &proto.ProjectMutationRequest{ActionId: "act-batch", ExpectedRevision: moved.GetSnapshot().GetRevision(), Change: &proto.ProjectMutationRequest_Batch{Batch: &proto.ProjectBatch{
			NewProjects: []*proto.ProjectNewProject{{Key: "k", Name: "Batch"}},
			Moves:       []*proto.ProjectMove{{ConversationId: "synthetic-other", NewProjectKey: "k"}, {ConversationId: "synthetic-third", NewProjectKey: "k"}}}}})
		if err != nil {
			t.Fatalf("cross-chat batch: %v", err)
		}
		batchProject := batch.GetResult().GetCreatedProjects()["k"]
		if batchProject == "" || filed(batch.GetSnapshot(), "synthetic-other") != batchProject || filed(batch.GetSnapshot(), "synthetic-third") != batchProject {
			t.Errorf("batch not filed: %v", batch.GetSnapshot())
		}
		undone, err := pinned.UndoProjectAction(ctx, "act-undo-batch", "act-batch")
		if err != nil || len(undone.GetUndoConflictReasons()) != 0 {
			t.Fatalf("cross-chat undo batch: %v %v", undone, err)
		}
		if filed(undone.GetSnapshot(), "synthetic-other") != project || filed(undone.GetSnapshot(), "synthetic-third") != "" {
			t.Errorf("undo batch: %v", undone.GetSnapshot())
		}
		deleted, err := pinned.MutateProjects(ctx, &proto.ProjectMutationRequest{ActionId: "act-delete", ExpectedRevision: undone.GetSnapshot().GetRevision(), Change: &proto.ProjectMutationRequest_Delete{Delete: &proto.ProjectDelete{ProjectId: project}}})
		if err != nil {
			t.Fatalf("delete project with other chat: %v", err)
		}
		if filed(deleted.GetSnapshot(), "synthetic-other") != "" {
			t.Errorf("delete left membership: %v", deleted.GetSnapshot())
		}
		undel, err := pinned.UndoProjectAction(ctx, "act-undo-delete", "act-delete")
		if err != nil || filed(undel.GetSnapshot(), "synthetic-other") != project {
			t.Fatalf("undo delete: %v %v", undel, err)
		}
		rev = undel.GetSnapshot().GetRevision()

		// Filing grants nothing else: other chats' owners, messages and paths
		// are unchanged, and non-filing writes to another chat stay fenced.
		if err := pinned.RenameConversation(ctx, "synthetic-other", "hijack"); err == nil {
			t.Errorf("rename of another chat admitted")
		}
		for id, want := range map[string]*proto.LifecycleOwner{"synthetic-other": other, "synthetic-third": third, "synthetic-projects": mainOwner} {
			if st, epoch := owner(id); st != proto.ConversationOwnerState_CONVERSATION_OWNER_STATE_OWNED || epoch != want.GetEpoch() {
				t.Errorf("owner of %s changed: %v %s want %s", id, st, epoch, want.GetEpoch())
			}
		}
		for id, before := range map[string]*proto.Conversation{"synthetic-other": otherBefore, "synthetic-third": thirdBefore} {
			after := convo(id)
			if after.GetTitle() != before.GetTitle() || after.GetProjectDir() != before.GetProjectDir() || after.GetDevWorkDir() != before.GetDevWorkDir() || after.GetTurnCount() != before.GetTurnCount() || after.GetLastTurnAt() != before.GetLastTurnAt() {
				t.Errorf("%s changed by filing: %v -> %v", id, before, after)
			}
		}

		// New project chat: owned from creation by this host.
		dir := t.TempDir()
		chatReq := &proto.CreateProjectChatRequest{ActionId: "act-chat", ExpectedRevision: rev, ProjectId: project, ConversationId: "synthetic-new", WorkDir: dir}
		chat, err := pinned.CreateProjectChat(ctx, chatReq)
		if err != nil || chat.GetConversationId() != "synthetic-new" || filed(chat.GetSnapshot(), "synthetic-new") != project {
			t.Fatalf("new project chat: %v, %v", chat, err)
		}
		st, newEpoch := owner("synthetic-new")
		if st != proto.ConversationOwnerState_CONVERSATION_OWNER_STATE_OWNED || newEpoch == "" {
			t.Errorf("new chat not owned: %v", st)
		}
		// Retry: replayed before acquisition, no second epoch.
		retry, err := pinned.CreateProjectChat(ctx, chatReq)
		if err != nil || !retry.GetResult().GetReplayed() || retry.GetConversationId() != "synthetic-new" {
			t.Errorf("retry: %v %v", retry, err)
		}
		if _, e := owner("synthetic-new"); e != newEpoch {
			t.Errorf("retry reacquired: %s -> %s", newEpoch, e)
		}
		rev = chat.GetSnapshot().GetRevision()
		// Conflict: existing IDs are never acquired or re-owned.
		for _, id := range []string{"synthetic-other", "synthetic-new"} {
			_, err := pinned.CreateProjectChat(ctx, &proto.CreateProjectChatRequest{ActionId: "act-conflict-" + id, ExpectedRevision: rev, ProjectId: project, ConversationId: id, WorkDir: dir})
			if status.Code(err) != codes.AlreadyExists {
				t.Errorf("existing %s: %v", id, err)
			}
		}
		if _, e := owner("synthetic-other"); e != other.GetEpoch() {
			t.Errorf("conflict changed other owner")
		}
		if _, e := owner("synthetic-new"); e != newEpoch {
			t.Errorf("conflict changed new owner")
		}
		// Failed initialization: nothing created, no ownership leaked, retry works.
		missing := filepath.Join(dir, "missing")
		if _, err := pinned.CreateProjectChat(ctx, &proto.CreateProjectChatRequest{ActionId: "act-fail", ExpectedRevision: rev, ProjectId: project, ConversationId: "synthetic-fail", WorkDir: missing}); status.Code(err) != codes.FailedPrecondition {
			t.Errorf("failed init: %v", err)
		}
		if st, _ := owner("synthetic-fail"); st != proto.ConversationOwnerState_CONVERSATION_OWNER_STATE_UNOWNED {
			t.Errorf("failed init leaked ownership: %v", st)
		}
		if _, err := authed.GetConversation(ctx, &proto.GetConversationRequest{ConversationId: "synthetic-fail"}); err == nil {
			t.Errorf("failed init left a chat")
		}
		ok, err := pinned.CreateProjectChat(ctx, &proto.CreateProjectChatRequest{ActionId: "act-fail-retry", ExpectedRevision: rev, ProjectId: project, ConversationId: "synthetic-fail", WorkDir: dir})
		if err != nil || ok.GetConversationId() != "synthetic-fail" {
			t.Errorf("create after failed init: %v %v", ok, err)
		}
	})
}
