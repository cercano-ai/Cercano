package server

import (
	"context"
	"testing"
	"time"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/dispatch"
	"cercano/source/server/internal/taskrun"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc/metadata"
)

func TestStopOwnedTask(t *testing.T) {
	s, o := preparedTerminalOwner(t)
	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()
	bind := func(id string) context.Context {
		return metadata.NewIncomingContext(ctx, metadata.Pairs("cercano-host-instance", o.Host, "cercano-conversation-id", o.Conversation, "cercano-ownership-epoch", o.Epoch, "cercano-terminal-attachment", id))
	}
	owner := bind("owner")
	work, a, w, err := s.BeginTerminalStream(owner, o.Conversation, broker.ForegroundWork)
	if err != nil {
		t.Fatal(err)
	}
	defer a.Detach()
	defer w.Complete()
	started := make(chan context.Context, 2)
	m, err := taskrun.NewPreparedOwned(s.persistSvc.Store().(conversation.TaskStore), func(c context.Context, spec dispatch.Spec) (dispatch.Result, error) {
		started <- c
		<-c.Done()
		return dispatch.Result{}, c.Err()
	}, nil, s.coexistence.admission, s.resolvePreparedTaskOwner)
	if err != nil {
		t.Fatal(err)
	}
	s.taskManager = m
	launch := func() (conversation.TaskRecord, context.Context) {
		t.Helper()
		r, err := m.Launch(work, dispatch.Spec{ConversationID: o.Conversation, Task: "controlled", Mode: dispatch.Agentic})
		if err != nil {
			t.Fatal(err)
		}
		select {
		case c := <-started:
			return r, c
		case <-ctx.Done():
			t.Fatal(ctx.Err())
			return r, nil
		}
	}
	first, c := launch()
	other, sibling := launch()
	req := &proto.StopOwnedTaskRequest{TaskId: first.ID, ParentId: o.Conversation, ChildId: other.ChildID}
	if r, err := s.StopOwnedTask(owner, req); err != nil || r.Requested {
		t.Fatal(r, err)
	}
	req.ChildId = first.ChildID
	if _, err := s.StopOwnedTask(bind("viewer"), req); err == nil {
		t.Fatal("viewer allowed")
	}
	if c.Err() != nil {
		t.Fatal("stopped before valid request")
	}
	if r, err := s.StopOwnedTask(owner, req); err != nil || !r.Requested {
		t.Fatal(r, err)
	}
	if r, err := s.StopOwnedTask(owner, req); err != nil || r.Requested {
		t.Fatal(r, err)
	}
	if c.Err() == nil || sibling.Err() != nil || work.Err() != nil {
		t.Fatal("unexpected cancellation scope")
	}

	current := bind("new")
	md, _ := metadata.FromIncomingContext(current)
	md.Set("cercano-takeover-terminal", "owner")
	takeover := metadata.NewIncomingContext(current, md)
	req.TaskId, req.ChildId = other.ID, other.ChildID
	if _, err := s.StopOwnedTask(takeover, req); err == nil {
		t.Fatal("stop accepted takeover metadata")
	}
	_, b, _, err := s.BeginTerminalStream(takeover, o.Conversation, 0)
	if err != nil {
		t.Fatal(err)
	}
	defer b.Detach()
	if _, err := s.StopOwnedTask(owner, req); err == nil || sibling.Err() != nil {
		t.Fatal("revoked client stopped task")
	}
	if r, err := s.StopOwnedTask(current, req); err != nil || !r.Requested || sibling.Err() == nil {
		t.Fatal(r, err)
	}
}
