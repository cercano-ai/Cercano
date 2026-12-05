package compactiongen

import (
	"context"
	"errors"
	"fmt"
	"sync/atomic"
	"time"

	"cercano/source/server/internal/broker"
)

// BeginOwnedWork must validate the exact identity and return its store-bound
// capability context. It must not acquire or select an owner by conversation ID.
type BeginOwnedWork func(context.Context, broker.Owner, broker.WorkKind) (context.Context, *broker.WorkTicket, error)

// ScheduledWork exposes completion and the retained ticket for explicit durable
// reconciliation after failure. Cancellation never resolves persistence failure.
type ScheduledWork struct {
	// JoinErr is the retained-work completion outcome, read only after Done.
	// Err remains the execution diagnostic; a joined inference failure need not
	// prevent ownership release when no persistence outcome is unresolved.
	JoinErr error
	Ticket  *broker.WorkTicket
	Done    chan struct{}
	Err     error // read only after Done closes
}

// Worker-loop persistence phases for settle-on-quit decisions. The zero value
// of ownedRun.phase is phaseWaiting.
const (
	phaseWaiting   int32 = 0
	phaseInference int32 = 1
	phaseWriteback int32 = 2
)

type ownedRun struct {
	owner  broker.Owner
	cancel context.CancelFunc
	quit   atomic.Bool
	// phase is the current persistence stage. Written with plain atomic stores;
	// the writeback store precedes the worker's quit load, and CancelOwned's
	// quit store (under g.mu) precedes its phase load, so a concurrent quit is
	// either observed as a discard by the worker or observed as writeback by
	// the canceller — never both missed.
	phase atomic.Int32
	// settled records that CancelOwned already settled the scoped account on a
	// proven quit-before-writeback. The worker's deferred settlement skips its
	// own finish when set.
	settled atomic.Bool
	// account is the scoped compaction account; nil for unscoped runs. Assigned
	// under g.mu in scheduleOwned so CancelOwned can settle it under the same
	// lock.
	account *scopedCompaction
}

// settleQuitLocked early-settles the scoped account when quit was observed and
// no writeback had started: the provider may still be stuck returning, but
// there is no persistence outcome left to resolve. Caller holds g.mu.
func (run *ownedRun) settleQuitLocked() {
	if run.account == nil {
		return
	}
	if !run.settled.CompareAndSwap(false, true) {
		return
	}
	switch run.phase.Load() {
	case phaseWaiting, phaseInference:
		run.account.root.Joined(nil)
		run.account.scope.Finalize(nil)
	default: // phaseWriteback
		// A write may already be in flight with an unknown outcome; never
		// settle while the write's ticket settlement is unresolved.
		run.settled.Store(false)
	}
}

// CancelOwned signals registered work and cancels it. Unscoped tickets are
// untouched. Scoped runs are settled immediately only when quit is proven to
// precede writeback (phase waiting/inference); a run already in writeback keeps
// its ticket open until its in-flight write attempt is recorded. The caller
// serializes future admission against terminal close.
func (g *Generator) CancelOwned(owner broker.Owner) {
	g.mu.Lock()
	defer g.mu.Unlock()
	for run := range g.owned {
		if run.owner == owner {
			run.quit.Store(true)
			run.cancel()
			run.settleQuitLocked()
		}
	}
}

type ownedPass struct {
	account           *scopedCompaction
	checkpointEntered bool
	retry             bool
	run               *ownedRun
	quitBeforeWrite   bool
	// GetTurns or GetCompaction returned before inference, save or usage.
	initialReadFailed bool
	// Set only after Advance returns a summarizer error without reaching writeback.
	inferenceOnlyFailure bool
	// Registration refused before any execution or persistence callback.
	executionRefused bool
	// Store explicitly refused SaveCompaction before entering mutation.
	writeRefused       bool
	verifiedCheckpoint bool
}

func (p *ownedPass) quitting() bool { return p != nil && p.run != nil && p.run.quit.Load() }

type ownedPassKey struct{}
type persistenceOutcomeKey struct{}

// WithPersistenceOutcome adapts legacy void write callbacks to owned execution.
func WithPersistenceOutcome(ctx context.Context, outcome func() error) context.Context {
	return context.WithValue(ctx, persistenceOutcomeKey{}, outcome)
}

func (g *Generator) reschedule(ctx context.Context, id string) {
	if p, ok := ctx.Value(ownedPassKey{}).(*ownedPass); ok {
		p.retry = true
		return
	}
	g.Schedule(id)
}

// ScheduleOwned is an opt-in counterpart to Schedule. Admission precedes the
// timer; one ticket spans every busy/backlog retry, execution and callback.
// Unlike legacy debouncing, separate admissions are not coalesced: cancellation
// and authority from different callers must never replace each other.
func (g *Generator) ScheduleOwned(parent context.Context, owner broker.Owner, begin BeginOwnedWork) (*ScheduledWork, error) {
	return g.scheduleOwned(parent, owner, begin, nil)
}

// ScheduleScoped retains the root until synchronous provider, store and
// callback return. An intentional quit that provably precedes any writeback
// (cancel observed while the run was still waiting or in inference) settles
// the scope immediately — Join and Finalize fire without waiting for a provider
// that may be stuck returning. A run already in writeback keeps the root until
// its in-flight write attempt is recorded.
// bind replaces inherited callback accounting with the exact admitted scope's reporter.
func (g *Generator) ScheduleScoped(parent context.Context, owner broker.Owner, begin BeginOwnedWork, bind ScopedBinding) (*ScheduledWork, error) {
	if bind == nil {
		return nil, errors.New("missing compaction callback binding")
	}
	return g.scheduleOwned(parent, owner, begin, bind)
}

func (g *Generator) scheduleOwned(parent context.Context, owner broker.Owner, begin BeginOwnedWork, bind ScopedBinding) (*ScheduledWork, error) {
	if begin == nil || owner.Conversation == "" {
		return nil, errors.New("owned compaction requires exact admission")
	}
	ctx, release, ok := g.startWork(parent)
	if !ok {
		return nil, context.Canceled
	}
	g.mu.Lock()
	enabled := g.enabled
	g.mu.Unlock()
	if !enabled {
		release()
		return nil, errors.New("compaction disabled")
	}
	ctx, cancel := context.WithCancel(ctx)
	run := &ownedRun{owner: owner, cancel: cancel}
	g.mu.Lock()
	g.owned[run] = struct{}{}
	g.mu.Unlock()
	releaseWorker := release
	release = func() {
		g.mu.Lock()
		delete(g.owned, run)
		g.mu.Unlock()
		cancel()
		releaseWorker()
	}
	ctx, ticket, err := begin(ctx, owner, broker.CallbackWork)
	if err != nil {
		release()
		return nil, err
	}
	if ctx == nil || ticket == nil {
		release()
		return nil, errors.New("invalid owned admission result")
	}
	ctx = broker.WithFailureRecorder(ctx, ticket.RecordFailure)
	var account *scopedCompaction
	if bind != nil {
		scope, e := ticket.OperationScope()
		if e != nil {
			release()
			_ = ticket.Complete()
			return nil, e
		}
		root, e := scope.RegisterJoin(broker.JoinCallback)
		if e != nil {
			_ = scope.Finalize(e)
			release()
			return nil, e
		}
		account = &scopedCompaction{scope: scope, root: root}
		ctx = bind(ctx, account.unknown, account.write)
		// Publish under g.mu: CancelOwned reads run.account under the same lock.
		g.mu.Lock()
		run.account = account
		g.mu.Unlock()
	}
	work := &ScheduledWork{Ticket: ticket, Done: make(chan struct{})}
	go func() {
		defer release()
		defer close(work.Done)
		defer func() {
			if r := recover(); r != nil {
				work.Err = fmt.Errorf("compaction panic: %v", r)
				if account != nil {
					account.blocked.Store(true)
				} else {
					_ = ticket.Advance(broker.PersistenceWork)
					_ = ticket.PersistenceFailed(broker.CausePanic)
				}
			}
			var err error
			if account != nil {
				if run.settled.Load() {
					// CancelOwned already settled the scope on proven
					// quit-before-writeback; finishing again would surface
					// staleness errors into work.Err.
					err = nil
				} else {
					err = account.finish(work.Err)
				}
			} else {
				err = ticket.Complete()
			}
			if err != nil {
				work.Err = errors.Join(work.Err, err)
				work.JoinErr = work.Err
			}
		}()
		for {
			timer := time.NewTimer(g.debounce)
			select {
			case <-ctx.Done():
				timer.Stop()
				work.Err = ctx.Err()
				return
			case <-timer.C:
			}
			if err := ctx.Err(); err != nil {
				work.Err = err
				return
			}
			g.mu.Lock()
			enabled := g.enabled
			g.mu.Unlock()
			if g.fenced.Load() || !enabled {
				return
			}
			// Reset to waiting at the top of each iteration so a retried pass
			// does not inherit the previous iteration's writeback phase.
			run.phase.Store(phaseWaiting)
			if err := ticket.Advance(broker.PersistenceWork); err != nil {
				work.Err = err
				return
			}
			// PersistenceWork conservatively covers inference as well: no authority gap
			// exists before either the store write or void usage callback can run.
			pass := &ownedPass{run: run, account: account}
			err := g.runCompaction(context.WithValue(ctx, ownedPassKey{}, pass), owner.Conversation)
			writeErr := ownedPersistenceOutcome(ctx)
			err = errors.Join(err, writeErr)
			if err != nil {
				work.Err = err
				// An error may follow a partially successful write. Keep the blocker until
				// an explicit reconciler establishes the durable outcome; never replay it.
				unclassified := !pass.initialReadFailed && !pass.inferenceOnlyFailure && !pass.executionRefused && !pass.writeRefused && !pass.quitBeforeWrite && !pass.verifiedCheckpoint
				if account != nil {
					// Checkpoint and callback failures have their own obligations.
					// Preserve the conservative hold on other unclassified failures.
					if unclassified && !pass.checkpointEntered && writeErr == nil {
						account.blocked.Store(true)
					}
				} else if unclassified || writeErr != nil {
					cause := broker.CauseExecution
					if writeErr != nil {
						cause = broker.CauseWrite
					}
					_ = ticket.PersistenceFailed(cause)
				}
				return
			}
			if !pass.retry {
				return
			}
			if err := ticket.Advance(broker.CallbackWork); err != nil {
				work.Err = err
				return
			}
		}
	}()
	return work, nil
}

func ownedPersistenceOutcome(ctx context.Context) error {
	if outcome, ok := ctx.Value(persistenceOutcomeKey{}).(func() error); ok {
		return outcome()
	}
	return nil
}
