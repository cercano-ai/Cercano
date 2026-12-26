package server

import (
	"cercano/source/server/internal/broker"
	"context"
	"log"
	pb "cercano/source/server/pkg/proto"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
)

// CancelClosingTasks cannot initiate a close or grant ownership. The existing
// terminal drain still waits for task results, child cleanup and safe writes.
func (s *Server) CancelClosingTasks(ctx context.Context, r *pb.LifecycleControlRequest) (*pb.LifecycleControlResponse, error) {
	l, err := s.control(ctx, r)
	if err != nil {
		return nil, err
	}
	o := controlOwner(r)
	if o.Conversation == "" || o.Epoch == "" || r.GetDestination().GetHost() == "" || r.GetDestination().GetBuild() == "" {
		return nil, status.Error(codes.InvalidArgument, "exact source owner and destination required")
	}
	if err := validateCutoverDestination(ctx, l, r); err != nil {
		return nil, err
	}
	reply := &pb.LifecycleControlResponse{Identity: l.controlIdentity()}
	// A normal close may win during destination verification. Never redirect a
	// late cancellation to a newer owner of the same conversation.
	state := l.terminalCloses.observe(o)
	if state == terminalComplete {
		return reply, nil
	}
	if state != terminalPending {
		return nil, status.Error(codes.FailedPrecondition, "no pending terminal close for this owner")
	}
	s.taskRunMu.Lock()
	manager := s.taskManager
	s.taskRunMu.Unlock()
	if manager != nil {
		manager.CancelConversation(o.Conversation, o.Epoch)
	}
	return reply, nil
}

// releaseParkedWork cancels executors parked on committed safe pauses across
// the closing owner's conversation tree. This host's own terminal release must
// converge: parked executors cannot progress without a session client, and
// their live admission tickets otherwise hold the drain open forever — the
// deferred release never commits and every reopen is refused. The durable
// pauses survive; a later review turn re-offers their pending requests.
func (s *Server) releaseParkedWork(o broker.Owner) {
	s.taskRunMu.Lock()
	manager := s.taskManager
	s.taskRunMu.Unlock()
	if manager == nil {
		return
	}
	if n := manager.ReleaseParked(o.Conversation, o.Epoch); n > 0 {
		log.Printf("[release] cancelled %d pause-parked executor(s) for conversation=%s host=%s", n, o.Conversation, o.Host)
	}
}
