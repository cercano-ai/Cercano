package server

import (
	"context"
	"sync"

	"cercano/source/server/internal/broker"
	"google.golang.org/grpc/stats"
)

// TerminalLifetimeStats tracks authenticated terminal bindings for the lifetime
// of their HTTP/2 connection, not an observer RPC. Install on the serving
// transport. TagConn alone grants no authority: BeginTerminalStream enrolls only
// after authenticated RPC dispatch and exact-owner admission.
func (s *Server) TerminalLifetimeStats() stats.Handler { return &terminalLifetimeStats{s: s} }

type terminalLifetimeKey struct{}
type terminalConnection struct {
	mu       sync.Mutex
	ended    bool
	bindings map[terminalLifetimeBinding]*broker.Attachment
}
type terminalLifetimeBinding struct {
	owner    broker.Owner
	terminal string
}
type terminalLifetimeStats struct{ s *Server }

func (h *terminalLifetimeStats) TagConn(ctx context.Context, _ *stats.ConnTagInfo) context.Context {
	return context.WithValue(ctx, terminalLifetimeKey{}, &terminalConnection{bindings: make(map[terminalLifetimeBinding]*broker.Attachment)})
}
func (h *terminalLifetimeStats) TagRPC(ctx context.Context, _ *stats.RPCTagInfo) context.Context {
	return ctx
}
func (h *terminalLifetimeStats) HandleRPC(context.Context, stats.RPCStats) {}
func (h *terminalLifetimeStats) HandleConn(ctx context.Context, event stats.ConnStats) {
	if _, ok := event.(*stats.ConnEnd); !ok {
		return
	}
	c, _ := ctx.Value(terminalLifetimeKey{}).(*terminalConnection)
	if c == nil {
		return
	}
	l, err := h.s.lifecycle()
	if err != nil {
		return
	}
	l.mu.Lock()
	defer l.mu.Unlock()
	c.mu.Lock()
	c.ended = true
	delete(l.terminalConnections, c)
	for key, a := range c.bindings {
		a.Detach()
		delete(c.bindings, key)
	}
	c.mu.Unlock()
}

// Enrollment, ConnEnd, and the host-wide last-client decision serialize on
// lifecycle mu. Lock order is lifecycle, connection, then broker admission.
func (l *coexistenceLifecycle) retainTerminalConnectionLocked(ctx context.Context, owner broker.Owner, id string) error {
	c, _ := ctx.Value(terminalLifetimeKey{}).(*terminalConnection)
	if c == nil {
		return nil
	} // Uninstrumented transports remain conservatively retained.
	c.mu.Lock()
	defer c.mu.Unlock()
	if c.ended {
		return broker.ErrAdmissionClosed
	}
	key := terminalLifetimeBinding{owner, id}
	if c.bindings[key] != nil {
		return nil
	}
	a, err := l.admission.AttachTerminal(owner, id)
	if err != nil {
		return err
	}
	c.bindings[key] = a
	if l.terminalConnections == nil {
		l.terminalConnections = make(map[*terminalConnection]bool)
	}
	l.terminalConnections[c] = true
	if l.terminalLifetimes == nil {
		l.terminalLifetimes = make(map[broker.Owner]bool)
	}
	l.terminalLifetimes[owner] = true
	return nil
}

// RetireSupersededCoexistence is called only after discovery proves this host
// superseded. Never use it for current-host idle retention or generic retirement.
// Owners without a positively tracked client lifetime remain retained, including
// accepted launches/handovers awaiting first authenticated terminal delivery.
func (s *Server) RetireSupersededCoexistence(ctx context.Context) error {
	l, err := s.lifecycle()
	if err != nil {
		return err
	}
	l.mu.Lock()
	// Do not drain any conversation while another authenticated host client
	// remains. Hold mu through closing admission so a concurrent enrollment
	// either wins this boundary or observes the closed exact-owner fence.
	if len(l.terminalConnections) != 0 || l.admission.HasAttachments() {
		l.mu.Unlock()
		return broker.ErrAdmissionBusy
	}
	for owner := range l.terminalLifetimes {
		if !l.ready[owner] || l.closures[owner] != nil || s.newChats.running(owner) {
			continue
		}
		ticket, e := l.admission.AdmitHostWork(broker.PersistenceWork)
		if e != nil {
			continue
		}
		closure, e := l.admission.DrainDisconnected(owner)
		if e != nil {
			_ = ticket.Complete()
			continue
		}
		r := &relinquishReservation{closure: closure, ticket: ticket}
		if l.closures == nil {
			l.closures = make(map[broker.Owner]*relinquishReservation)
		}
		l.closures[owner] = r
		if closure.Drained() {
			_ = l.commitRelinquishLocked(context.Background(), owner, r, nil)
		} else {
			_ = closure.WhenDrained(func() {
				l.mu.Lock()
				defer l.mu.Unlock()
				_ = l.commitRelinquishLocked(context.Background(), owner, r, nil)
			})
		}
	}
	l.mu.Unlock()
	return s.RetireCoexistence(ctx)
}
