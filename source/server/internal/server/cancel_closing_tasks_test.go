package server

import (
	"context"
	"testing"
	"time"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/dispatch"
	"cercano/source/server/internal/taskrun"
	pb "cercano/source/server/pkg/proto"
)

func TestResumeCancelsClosingTasks(t *testing.T) {
	h := newPhase1CloseHarness(t)
	h.serve(t)
	cap := h.a.coexistence.owners[h.old.Conversation]
	started := make(chan struct{})
	stopped := make(chan struct{})
	m, err := taskrun.NewPreparedOwnedCompletion(h.a.coexistence.store.(conversation.TaskStore), func(ctx context.Context, _ dispatch.Spec) (dispatch.Result, error) {
		close(started)
		<-ctx.Done()
		close(stopped)
		return dispatch.Result{}, ctx.Err()
	}, func(context.Context, broker.Owner, string) error { return nil }, h.a.coexistence.admission, func(context.Context, string) (*conversation.Ownership, error) { return cap, nil })
	if err != nil {
		t.Fatal(err)
	}
	defer func() {
		ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
		defer cancel()
		if err := m.Close(ctx); err != nil {
			t.Error(err)
		}
	}()
	h.a.taskRunMu.Lock()
	h.a.taskManager = m
	h.a.taskRunMu.Unlock()
	task, err := m.Launch(h.stale, dispatch.Spec{ConversationID: h.old.Conversation, Task: "wait for cancellation"})
	if err != nil {
		t.Fatal(err)
	}
	select {
	case <-started:
	case <-h.ctx.Done():
		t.Fatal(h.ctx.Err())
	}
	op := &pb.LifecycleControlRequest{Target: h.a.coexistence.controlIdentity(), Source: h.a.coexistence.controlIdentity(), Destination: h.b.coexistence.controlIdentity(), DestinationEndpoint: h.request.DestinationEndpoint, Management: true, HandoverId: "test", Owner: wireOwner(h.old)}
	if _, err := h.source.CancelClosingTasks(h.ctx, op); err == nil {
		t.Fatal("accepted cancellation before terminal close")
	}
	h.closeTerminal(t)
	op.Owner.Epoch = "stale"
	if _, err := h.source.CancelClosingTasks(h.ctx, op); err == nil {
		t.Fatal("accepted stale cancellation")
	}

	req := &pb.ObserveTerminalCloseRequest{Target: h.a.coexistence.controlIdentity(), Owner: wireOwner(h.old)}
	reply, err := h.source.ObserveTerminalClose(h.ctx, req)
	if err != nil || reply.GetState() != terminalPending {
		t.Fatalf("observation %v %v", reply, err)
	}
	select {
	case <-stopped:
		t.Fatal("quit or observation canceled task")
	default:
	}
	h.resume(t, false)
	row, err := h.b.coexistence.store.(conversation.TaskStore).GetTask(h.ctx, h.old.Conversation, task.ID)
	if err != nil || row.Status != "stopped" {
		t.Fatalf("task status %q: %v", row.Status, err)
	}
}
