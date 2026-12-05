package server

import (
	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/compactiongen"
	"cercano/source/server/internal/conversation"
	persistsvc "cercano/source/server/internal/hostsvc/persistence"
	"cercano/source/server/internal/recap"
	"context"
	"log"
	"time"
)

// compactionShutdownJoinTimeout bounds the shutdown join on compaction
// producers. Their provider callbacks are canceled at Close but may stay stuck
// returning, so an unbounded join would hold process shutdown open forever.
// The bound stays short: producers that missed the grace window are reported
// and finish on their own, while shutdown ownership still covers everything
// that actually returned in time.
const compactionShutdownJoinTimeout = time.Second

// PreparedSchedulingFactory creates host-owned producers on the prepared store.
// It must not start legacy schedules. Nil producers leave that producer disabled.
// It is only invoked by explicit prepared construction, never canonical startup.
type PreparedSchedulingFactory func(conversation.Store) (*recap.Generator, *compactiongen.Generator)

type preparedScheduling struct {
	recap      *recap.Generator
	compaction *compactiongen.Generator
}

func (s *Server) installPreparedScheduling(a *agent.Agent, factory PreparedSchedulingFactory) {
	r, c := factory(s.persistSvc.Store())
	s.preparedScheduling = &preparedScheduling{r, c}
	// Ordinary regeneration must use the same owned producer (and shutdown
	// root) as request-path scheduling, never a separate ID-only generator.
	// Prepared persistence remains frozen and must not expose regeneration.
	if s.ordinaryGeneration {
		s.persistSvc.SetCompactionGenerator(c)
	}
	agent.WithOwnedScheduling(&agent.OwnedScheduling{
		ReportFailure: func(ctx context.Context, err error) { persistsvc.ReportWriteFailure(ctx, err, broker.CauseScheduling) },
		Recap: func(ctx context.Context, id string) error {
			cap, err := s.resolvePreparedTaskOwner(ctx, id)
			if err != nil {
				return err
			}
			owner := ownerOf(cap)
			if s.workFenced.Load() {
				return broker.ErrAdmissionStale
			}
			if r == nil {
				return nil
			}
			// Serialize admission with dispatch finalization and retain the producer
			// result so child ownership cannot be released under delayed writeback.
			scope, _ := ctx.Value(preparedDispatchKey{}).(*preparedDispatchScope)
			if scope != nil {
				scope.mu.Lock()
				defer scope.mu.Unlock()
				if scope.closed {
					return broker.ErrAdmissionClosed
				}
			}
			work, err := r.ScheduleScoped(ctx, owner, s.admitRecap, persistsvc.BindScopedRecap)
			if err == nil && scope != nil {
				scope.waits = append(scope.waits, func() error { <-work.Done; return work.JoinErr })
			}
			return err
		},
		Compaction: func(ctx context.Context, id string) error {
			cap, err := s.resolvePreparedTaskOwner(ctx, id)
			if err != nil {
				return err
			}
			owner := ownerOf(cap)
			if s.workFenced.Load() {
				return broker.ErrAdmissionStale
			}
			if c == nil {
				return nil
			}
			// Serialize admission with dispatch finalization and retain the producer
			// result so child ownership cannot be released under delayed writeback.
			scope, _ := ctx.Value(preparedDispatchKey{}).(*preparedDispatchScope)
			if scope != nil {
				scope.mu.Lock()
				defer scope.mu.Unlock()
				if scope.closed {
					return broker.ErrAdmissionClosed
				}
			}
			// Non-foreground continuations may still be admitted during drain.
			// An accepted turn finishing after quit must not restart compaction.
			l := s.coexistence
			l.mu.Lock()
			defer l.mu.Unlock()
			if r := l.closures[owner]; r != nil && r.intentionalQuit {
				return nil
			}
			work, err := c.ScheduleScoped(ctx, owner, func(ctx context.Context, owner broker.Owner, kind broker.WorkKind) (context.Context, *broker.WorkTicket, error) {
				return s.admitRetainedLocked(ctx, owner, kind, l)
			}, persistsvc.BindScopedCompaction)
			if err == nil && scope != nil {
				scope.waits = append(scope.waits, func() error { <-work.Done; return work.JoinErr })
			}
			return err
		},
	})(a)
}

func (p *preparedScheduling) fence() {
	if p == nil {
		return
	}
	if p.recap != nil {
		p.recap.Fence()
	}
	if p.compaction != nil {
		p.compaction.Fence()
	}
}
func (p *preparedScheduling) close() {
	if p == nil {
		return
	}
	p.fence()
	// Cancellation is not completion: retain shutdown ownership until all writes
	// and final callbacks really return, independently of any requesting RPC.
	if p.recap != nil {
		_ = p.recap.Close(context.Background())
	}
	if p.compaction != nil {
		// A provider callback observing cancellation can still take unbounded
		// time to return, so the worker join is bounded the way other shutdown
		// joins in this package derive a detached deadline. On expiry Close
		// surfaces the producers-still-running outcome; the workers themselves
		// are never detached or killed — they keep running to completion on the
		// generator's own root context.
		join, cancel := context.WithTimeout(context.Background(), compactionShutdownJoinTimeout)
		defer cancel()
		if err := p.compaction.Close(join); err != nil {
			log.Printf("prepared compaction shutdown join: producers still running after %v: %v",
				compactionShutdownJoinTimeout, err)
		}
	}
}

// Unlike BeginRetainedWork this exact admission installs no legacy failure latch.
func (s *Server) admitRecap(ctx context.Context, owner broker.Owner, kind broker.WorkKind) (context.Context, *broker.WorkTicket, error) {
	l, err := s.lifecycle()
	if err != nil {
		return nil, nil, err
	}
	l.mu.Lock()
	defer l.mu.Unlock()
	return s.admitRetainedLocked(ctx, owner, kind, l)
}
