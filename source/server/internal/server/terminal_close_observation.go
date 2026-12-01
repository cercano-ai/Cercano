package server

import (
	"context"
	"sync"

	"cercano/source/server/internal/broker"
	pb "cercano/source/server/pkg/proto"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
)

const (
	terminalPending    = pb.TerminalCloseState_TERMINAL_CLOSE_STATE_PENDING
	terminalBlocked    = pb.TerminalCloseState_TERMINAL_CLOSE_STATE_BLOCKED
	terminalComplete   = pb.TerminalCloseState_TERMINAL_CLOSE_STATE_COMPLETE
	terminalNoEvidence = pb.TerminalCloseState_TERMINAL_CLOSE_STATE_NO_EVIDENCE
)

type terminalCloseRecord struct {
	owner broker.Owner
	drain *broker.Closure // only while waiting for the enrolled work
	state pb.TerminalCloseState
}

// FIFO by close acceptance, not observation. Updates never resurrect evicted
// records. No lifecycle mutex, database or cleanup callback on the read path.
type terminalCloseHistory struct {
	mu      sync.Mutex
	records [64]terminalCloseRecord
	next    int
}

func (h *terminalCloseHistory) begin(owner broker.Owner, drain *broker.Closure) {
	h.mu.Lock()
	defer h.mu.Unlock()
	h.records[h.next] = terminalCloseRecord{owner, drain, terminalPending}
	h.next = (h.next + 1) % len(h.records)
}

func (h *terminalCloseHistory) update(owner broker.Owner, state pb.TerminalCloseState) {
	h.mu.Lock()
	defer h.mu.Unlock()
	for i := range h.records {
		if h.records[i].owner == owner {
			h.records[i] = terminalCloseRecord{owner: owner, state: state}
			return
		}
	}
}

func (h *terminalCloseHistory) observe(owner broker.Owner) pb.TerminalCloseState {
	h.mu.Lock()
	defer h.mu.Unlock()
	for _, record := range h.records {
		if record.owner != owner {
			continue
		}
		if record.drain != nil {
			s, err := record.drain.Status()
			if err != nil {
				return terminalNoEvidence
			}
			if s.UncertainTickets != 0 || s.FailedJoins != 0 || s.FencedRequiredWrites != 0 {
				return terminalBlocked
			}
		}
		return record.state
	}
	return terminalNoEvidence
}

func (s *Server) ObserveTerminalClose(ctx context.Context, req *pb.ObserveTerminalCloseRequest) (*pb.ObserveTerminalCloseResponse, error) {
	r := &pb.LifecycleControlRequest{Target: req.GetTarget(), Owner: req.GetOwner()}
	l, err := s.control(ctx, r)
	if err != nil {
		return nil, err
	}
	o := controlOwner(r)
	if o.Host != l.options.Host || o.Conversation == "" || o.Epoch == "" {
		return nil, status.Error(codes.InvalidArgument, "exact source owner required")
	}
	return &pb.ObserveTerminalCloseResponse{State: l.terminalCloses.observe(o)}, nil
}
