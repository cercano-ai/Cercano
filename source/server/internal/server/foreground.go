package server

import (
	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/conversation"
	persistsvc "cercano/source/server/internal/hostsvc/persistence"
	"cercano/source/server/pkg/proto"
	"context"
	"database/sql"
	"errors"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/metadata"
	"google.golang.org/grpc/status"
	"sync/atomic"

	"cercano/source/server/internal/broker"
)

type foregroundKey struct{}
type foregroundWork struct {
	cancel           context.CancelFunc
	owner            broker.Owner
	attachment       *broker.Attachment
	ticket           *broker.WorkTicket
	scope            *broker.OperationScope
	failed           atomic.Bool
	unsavedAssistant atomic.Bool
}

// Admission precedes every foreground side effect. The transport attachment is
// only a reference; completing it never releases durable conversation ownership.
func (s *Server) beginForeground(ctx context.Context, id string) (context.Context, *foregroundWork, error) {
	return s.admitForeground(ctx, id, false)
}

func (s *Server) beginForegroundTurn(ctx context.Context, id string) (context.Context, *foregroundWork, error) {
	return s.admitForeground(ctx, id, true)
}

func (s *Server) admitForeground(ctx context.Context, id string, scoped bool) (context.Context, *foregroundWork, error) {
	if s.coexistence == nil {
		return ctx, nil, nil
	}
	ctx, attachment, ticket, err := s.BeginTerminalStream(ctx, id, broker.ForegroundWork)
	if err != nil {
		return nil, nil, err
	}
	owner, _, _ := ParseTerminalBinding(ctx, id)
	var scope *broker.OperationScope
	if scoped {
		scope, err = ticket.OperationScope()
		if err != nil {
			attachment.Detach()
			_ = ticket.Complete()
			return nil, nil, err
		}
	}
	ctx, cancel := context.WithCancel(ctx)
	w := &foregroundWork{scope: scope, owner: owner, attachment: attachment, ticket: ticket, cancel: cancel}
	go func(done <-chan struct{}) {
		select {
		case <-attachment.Cutover():
			cancel()
		case <-done:
		}
	}(ctx.Done())
	ctx = context.WithValue(ctx, foregroundKey{}, w)
	if scoped {
		ctx = broker.WithFailureRecorder(ctx, ticket.RecordFailure)
	}
	ctx = persistsvc.WithWriteFailureCause(ctx, func(err error, cause broker.FailureCause) {
		if scoped && persistsvc.IsUnsavedAssistantToolInput(err) {
			w.unsavedAssistant.Store(true)
		}
		w.failed.Store(true)
		if !scoped {
			_ = ticket.Advance(broker.PersistenceWork)
			_ = ticket.PersistenceFailed(cause)
		}
	})
	if !scoped {
		return ctx, w, nil
	}
	return bindScopedAccounting(ctx, ticket, scope), w, nil
}

func bindScopedAccounting(ctx context.Context, ticket *broker.WorkTicket, scope *broker.OperationScope) context.Context {
	gateCtx := ctx
	join := func(kind broker.JoinKind) (func(), error) {
		j, err := scope.RegisterJoin(kind)
		if err != nil {
			// Registration was fenced. Do not execute or silently discharge required work.
			_ = ticket.PersistenceFailed(broker.CauseScheduling)
			return nil, err
		}
		return func() { _ = j.Joined(nil) }, nil
	}
	return conversation.WithForegroundAccounting(ctx, &conversation.ForegroundAccounting{
		Fail: func(err error) { persistsvc.ReportAccountedFailure(gateCtx, err) },
		BeginWrite: func(p conversation.WritePolicy) (func(conversation.StorageResult) error, error) {
			w, e := scope.RegisterWrite(p)
			if e != nil {
				// A legacy report may describe an already-entered write. Fail closed
				// on this exact ticket even if registration has just been fenced.
				_ = ticket.PersistenceFailed(broker.CauseTurnWrite)
				return nil, e
			}
			return w.Record, nil
		},
		BeginCallback: func() (func(), error) { return join(broker.JoinCallback) },
		BeginRequired: func() (func(), error) { return join(broker.JoinRequiredHandoff) }})
}
func (w *foregroundWork) checkUnsavedAssistant() error {
	if w != nil && w.unsavedAssistant.Load() {
		return status.Error(codes.Internal, "assistant output was not saved (malformed tool input)")
	}
	return nil
}

func (w *foregroundWork) check() error {
	if err := w.checkUnsavedAssistant(); err != nil {
		return err
	}
	if w != nil && w.failed.Load() {
		if w.scope == nil {
			return status.Error(codes.Internal, "foreground persistence failed; ownership retained")
		}
		return status.Error(codes.Internal, "foreground operation failed")
	}
	return nil
}
func (w *foregroundWork) finish() { w.finishResult(w.check()) }

func (w *foregroundWork) finishResult(executionErr error) {
	if w == nil {
		return
	}
	if w.cancel != nil {
		w.cancel()
	}
	defer w.attachment.Detach()
	if w.scope != nil {
		_ = w.scope.Finalize(executionErr)
	} else {
		_ = w.ticket.Complete()
	}
}

type foregroundStream struct {
	proto.Agent_StreamProcessRequestServer
	ctx  context.Context
	work *foregroundWork
}

func (s *foregroundStream) Context() context.Context { return s.ctx }
func (s *foregroundStream) Send(r *proto.StreamProcessResponse) error {
	if r.GetFinalResponse() != nil {
		if err := s.work.check(); err != nil {
			return err
		}
	}
	return s.Agent_StreamProcessRequestServer.Send(r)
}

// Legacy agent execution needs the same broker exclusion as the tool loop.
func (s *Server) foregroundAgentTurn(ctx context.Context, conversation string, w *foregroundWork) (context.Context, func()) {
	if w == nil {
		return ctx, func() {}
	}
	ctx, gen, release := s.beginTurn(ctx, conversation)
	ctx = agent.WithTurnWriteFence(ctx, func() (func(), bool) {
		return s.turnBroker.BeginWrite(conversation, gen)
	})
	return ctx, func() {
		release()
		if !w.failed.Load() {
			_ = s.notifyOwnedTaskChange(context.WithoutCancel(ctx), w.owner, conversation)
		}
	}
}

// Admit against the exact pinned ancestor, never the requested child identity.
// The persistence layer validates ancestry again under its write mutex and
// checks that ancestor's live store-bound capability in the write transaction.
func (s *Server) beginChildVisibility(ctx context.Context, child string) (context.Context, *foregroundWork, error) {
	if s.coexistence == nil {
		return s.beginForeground(ctx, child)
	}
	md, _ := metadata.FromIncomingContext(ctx)
	ids := md.Get("cercano-conversation-id")
	if len(ids) != 1 || child == "" || child == ids[0] {
		return nil, nil, status.Error(codes.InvalidArgument, "child visibility requires pinned ancestor")
	}
	// A terminal task can have failed routing before dispatch created its child
	// conversation. Restore that normal metadata row, not a second visibility
	// store. Only an exact durable parent/task relationship may take this path.
	if _, err := s.persistSvc.Store().Get(ctx, child); errors.Is(err, sql.ErrNoRows) {
		return s.beginMissingTaskVisibility(ctx, ids[0], child)
	}
	// Reject a foreign target before admitting retained work. The store repeats
	// this check transactionally; this early check is not the write authority.
	seen := map[string]bool{}
	for id := child; id != ids[0]; {
		if id == "" || seen[id] {
			return nil, nil, status.Error(codes.PermissionDenied, "unrelated child")
		}
		seen[id] = true
		info, err := s.persistSvc.Store().Get(ctx, id)
		if err != nil || info.Kind != "subagent" {
			return nil, nil, status.Error(codes.PermissionDenied, "unrelated child")
		}
		id = info.ParentID
	}
	ctx, work, err := s.beginForeground(ctx, ids[0])
	if err != nil {
		return nil, nil, err
	}
	return conversation.WithChildVisibilityOwner(ctx, ids[0]), work, nil
}

// Repair only terminal tasks whose execution never acquired the child identity.
// beginPreparedDispatch refuses existing/released/foreign ownership, so closing
// a tab cannot adopt an interrupted execution or compete with a running child.
func (s *Server) beginMissingTaskVisibility(ctx context.Context, parent, child string) (context.Context, *foregroundWork, error) {
	store := s.persistSvc.Store()
	tasks, ok := store.(conversation.TaskStore)
	if !ok {
		return nil, nil, status.Error(codes.PermissionDenied, "unrelated child")
	}
	task, err := tasks.GetTaskByChild(ctx, parent, child)
	if err != nil {
		return nil, nil, status.Error(codes.PermissionDenied, "unrelated child")
	}
	if !task.Terminal() {
		return nil, nil, status.Error(codes.FailedPrecondition, "task is still starting; retry closing its tab after startup finishes")
	}
	ctx, work, err := s.beginForeground(ctx, parent)
	if err != nil {
		return nil, nil, err
	}
	scoped, complete, err := s.beginPreparedDispatch(ctx, parent, child)
	if err != nil {
		work.finish()
		return nil, nil, err
	}
	err = store.EnsureSubagentConversation(scoped, child, parent, task.WorkDir, "", nil)
	err = errors.Join(err, complete(err))
	if err != nil {
		persistsvc.ReportWriteFailure(ctx, err)
		work.finish()
		return nil, nil, err
	}
	return conversation.WithChildVisibilityOwner(ctx, parent), work, nil
}
