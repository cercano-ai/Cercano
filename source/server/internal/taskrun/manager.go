// Package taskrun owns independent delegated executions for one host lifetime.
// It deliberately does not own routing or grants: the injected executor must
// enforce the same policy as synchronous dispatch.
package taskrun

import (
	"context"
	"crypto/rand"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"sync"
	"sync/atomic"
	"time"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/dispatch"
)

type Executor func(context.Context, dispatch.Spec) (dispatch.Result, error)

// ErrTerminalTransitionRejected means no durable terminal transition was
// confirmed. It remains unresolved even if another writer may have finished it.
var ErrTerminalTransitionRejected = errors.New("task terminal transition was not applied")

type execution struct {
	budgetFenced bool // guarded by mu; never continue or terminalize a blocked budget transition
	terminal     *broker.ReservedWrite
	handoff      *broker.ScopeJoin
	extension    *extensionWait
	parent       string
	cancel       context.CancelFunc
	done         chan struct{}
	stop         bool
	persistErr   error
	ticket       *broker.WorkTicket
	scope        *broker.OperationScope
	owner        broker.Owner
}
type Manager struct {
	suiteScope       func(context.Context, string, string) (context.Context, func(error) error, error)
	extensions       bool
	budgetEligible   BudgetReviewEligibility
	budgetMultiplier int64
	budgetNotify     func(context.Context, broker.Owner, string) error
	admission        *broker.Admission
	ownership        OwnershipResolver
	mu               sync.Mutex
	store            conversation.TaskStore
	execute          Executor
	ctx              context.Context
	cancel           context.CancelFunc
	active           map[string]*execution
	cutoverParents   map[string]bool
	cutoverEpoch     map[string]string
	childParents     map[string]string
	// waitWake holds one edge-triggered wake channel per registered Wait on a
	// still-running task, keyed by the waiter's parent conversation. Only a
	// completion signaled AFTER registration can wake a waiter, so
	// notifications already pending when the wait began never replay into a
	// busy loop.
	waitWake map[string][]chan struct{}
	// offerAttempts tracks bounded re-offers per child task id (guarded by mu).
	offerAttempts map[string]int
	closed        atomic.Bool
	wg            sync.WaitGroup
	// Notify is nonblocking host scheduling, not a turn-scoped progress callback.
	notify      func(string)
	notifyOwned OwnedCompletion
}

// SetSuiteScope configures child conversation ownership before publishing a prepared manager.
func (m *Manager) SetSuiteScope(begin func(context.Context, string, string) (context.Context, func(error) error, error)) {
	m.suiteScope = begin
}

// New reconciles prior unfinished executions exactly once per host lifetime.
// A manager must not be constructed per tool call or per client attachment.
func New(store conversation.TaskStore, execute Executor, notify func(string)) (*Manager, error) {
	return newManagerWithInitialization(store, execute, notify, true)
}

// NewPrepared constructs a manager without schema initialization or broad
// reconciliation. The caller must have prepared and validated the store and
// must enforce ownership before enabling coexistence. This constructor alone
// provides no ownership fencing or recovery.
func NewPrepared(store conversation.TaskStore, execute Executor, notify func(string)) (*Manager, error) {
	return newManagerWithInitialization(store, execute, notify, false)
}

// OwnershipResolver returns the exact scoped capability for a launch. It must
// not acquire or transfer ownership; the host retains authority and its OS lock.
type OwnershipResolver func(context.Context, string) (*conversation.Ownership, error)

// NewPreparedOwned integrates an already prepared store with existing admission
// and ownership capabilities. It never initializes, reconciles, or acquires
// ownership. The launch capability is retained unchanged through writeback.
func NewPreparedOwned(store conversation.TaskStore, execute Executor, notify func(string), admission *broker.Admission, ownership OwnershipResolver) (*Manager, error) {
	if admission == nil || ownership == nil {
		return nil, errors.New("admission and ownership resolver are required")
	}
	m, err := NewPrepared(store, execute, notify)
	if err != nil {
		return nil, err
	}
	m.admission, m.ownership = admission, ownership
	return m, nil
}

// OwnedCompletion bridges a durable terminal commit to host scheduling. The
// context retains launch values and ownership, but not turn cancellation. The
// exact owner must never be resolved again by conversation ID. The callback runs
// outside the manager lock under the task ticket; it may admit queued host work
// before returning. An error retains the callback ticket and unresolved outcome,
// suppresses completion wakes, and is never automatically replayed.
type OwnedCompletion func(context.Context, broker.Owner, string) error

// NewPreparedOwnedCompletion is NewPreparedOwned with an exact-owner completion
// bridge. Existing constructors retain their legacy notification behavior.
func NewPreparedOwnedCompletion(store conversation.TaskStore, execute Executor, notify OwnedCompletion, admission *broker.Admission, ownership OwnershipResolver) (*Manager, error) {
	m, err := NewPreparedOwned(store, execute, nil, admission, ownership)
	if err != nil {
		return nil, err
	}
	m.notifyOwned = notify
	return m, nil
}

func newManagerWithInitialization(store conversation.TaskStore, execute Executor, notify func(string), initialize bool) (*Manager, error) {
	if store == nil || execute == nil {
		return nil, errors.New("task persistence and executor are required")
	}
	ctx, cancel := context.WithCancel(context.Background())
	if initialize {
		if err := store.InitTasks(ctx); err != nil {
			cancel()
			return nil, err
		}
		if err := store.ReconcileTasks(ctx); err != nil {
			cancel()
			return nil, err
		}
	}
	return &Manager{store: store, execute: execute, ctx: ctx, cancel: cancel, active: make(map[string]*execution), waitWake: make(map[string][]chan struct{}), offerAttempts: make(map[string]int), notify: notify}, nil
}

// incrementOfferAttempts bumps the bounded re-offer counter for a child task
// after a review turn ended without a recorded decision, returning the new
// total.
func (m *Manager) incrementOfferAttempts(id string) int {
	m.mu.Lock()
	defer m.mu.Unlock()
	if m.offerAttempts == nil {
		m.offerAttempts = make(map[string]int)
	}
	m.offerAttempts[id]++
	return m.offerAttempts[id]
}

// clearOfferAttempts drops the bounded re-offer counter for a task once a
// decision (approve or explicit decline) has been recorded for its pending
// request.
func (m *Manager) clearOfferAttempts(id string) {
	m.mu.Lock()
	defer m.mu.Unlock()
	delete(m.offerAttempts, id)
}

func (m *Manager) Launch(ctx context.Context, spec dispatch.Spec) (conversation.TaskRecord, error) {
	row, _, err := m.LaunchWithAccounting(ctx, spec)
	return row, err
}

// LaunchWithAccounting also tells a reporting adapter whether the task ticket
// accounted for the insert. A pre-admission error has no such accounting.
func (m *Manager) LaunchWithAccounting(ctx context.Context, spec dispatch.Spec) (conversation.TaskRecord, bool, error) {
	if spec.ConversationID == "" || spec.Task == "" {
		return conversation.TaskRecord{}, false, errors.New("task and parent conversation are required")
	}
	if err := ctx.Err(); err != nil {
		return conversation.TaskRecord{}, false, err
	}
	var entropy [16]byte
	if _, err := rand.Read(entropy[:]); err != nil {
		return conversation.TaskRecord{}, false, err
	}
	now := time.Now()
	t := conversation.TaskRecord{ID: "task_" + hex.EncodeToString(entropy[:]), ParentID: spec.ConversationID, Status: "accepted", ChildID: conversation.NewID(), Task: spec.Task, WorkDir: spec.WorkDir, CreatedAt: now, UpdatedAt: now}
	var suite landing
	if spec.SuiteSHA != "" {
		t.ID = "suite_" + hex.EncodeToString(entropy[:])
	}
	var ticket *broker.WorkTicket
	var identity broker.Owner
	if m.admission != nil {
		owner, err := m.ownership(ctx, t.ParentID)
		if err != nil {
			return conversation.TaskRecord{}, false, err
		}
		if owner == nil || owner.ConversationID() != t.ParentID {
			return conversation.TaskRecord{}, false, errors.New("task ownership scope mismatch")
		}
		identity = broker.Owner{Conversation: owner.ConversationID(), Host: owner.HostInstance(), Epoch: owner.Epoch()}
		ticket, err = m.admission.AdmitWork(identity, broker.TaskAcceptanceWork)
		if err != nil {
			return conversation.TaskRecord{}, false, err
		}
		ctx = conversation.WithOwnership(ctx, owner)
	}
	// Snapshot trusted configuration, then call host code without manager locks.
	// No capability means ordinary terminal exhaustion, not an unreviewable pause.
	m.mu.Lock()
	eligible := m.budgetEligible
	m.mu.Unlock()
	canReview := eligible != nil && eligible(ctx, t.ParentID)
	// Resolve/admit before taking mu: lifecycle resolvers may reenter manager
	// inspection while holding host locks. Recheck closure after admission so a
	// concurrent Close cannot race WaitGroup.Add or leave an accepted task behind.
	storage := m.lockTaskStorage()
	defer storage.release()
	if m.closed.Load() || m.cutoverLocked(t.ParentID, identity) {
		storage.unlock()
		if ticket != nil {
			_ = ticket.Complete()
		}
		return conversation.TaskRecord{}, false, errors.New("task host is shutting down")
	}
	// Acknowledge only durable acceptance. A canceled caller cannot leave a
	// fictitious task handle if persistence failed.
	e := &execution{ticket: ticket, owner: identity, parent: t.ParentID, done: make(chan struct{})}
	if err := m.insertTask(ctx, t, e, &storage.diagnostic); err != nil {
		storage.unlock()
		defer e.finishOperation(err)
		storage.deliver()
		return conversation.TaskRecord{}, ticket != nil, err
	}
	// As on main, register the suite in durable acceptance order, before
	// unlocking. Suite execution and storage observers run outside mu.
	var registrationErr error
	if spec.SuiteSHA != "" {
		suite, registrationErr = registerLanding(ctx, spec.WorkDir, spec.SuiteSHA, spec.SuiteTrunk)
	}
	// Preserve policy/context values, not the launching turn's cancellation or
	// deadline. The manager provides the only execution lifetime here.
	child, cancel := context.WithCancel(context.WithoutCancel(ctx))
	stopHost := context.AfterFunc(m.ctx, cancel)
	e.cancel = cancel
	m.active[t.ID] = e
	if m.childParents == nil {
		m.childParents = make(map[string]string)
	}
	m.childParents[t.ChildID] = t.ParentID
	spec.Tools = append([]string(nil), spec.Tools...)
	spec.SubConversationID = t.ChildID
	spec.BudgetPause = nil
	if m.extensions && canReview {
		spec.BudgetPause = m.pauseHandler(t, e)
	}
	spec.Emit = nil // main-turn callbacks must never escape into independent work
	m.wg.Add(1)
	storage.unlock()
	go func() {
		defer m.wg.Done()
		defer stopHost()
		defer cancel()
		m.runWithSuite(child, t, spec, e, suite, registrationErr)
	}()
	return t, ticket != nil, nil
}
func (m *Manager) run(ctx context.Context, t conversation.TaskRecord, spec dispatch.Spec, e *execution) {
	m.runWithSuite(ctx, t, spec, e, landing{}, nil)
}
func (m *Manager) runWithSuite(ctx context.Context, t conversation.TaskRecord, spec dispatch.Spec, e *execution, suite landing, registrationErr error) {
	if e.ticket != nil {
		_ = e.ticket.Advance(broker.TaskExecutionWork)
	}
	var result dispatch.Result
	var runErr error
	func() {
		defer func() {
			if p := recover(); p != nil {
				runErr = fmt.Errorf("task executor panic: %v", p)
			}
		}()
		if spec.Restart == nil {
			if err := m.startTask(ctx, t, e); err != nil {
				runErr = err
				return
			}
		}
		if spec.SuiteSHA != "" {
			if registrationErr != nil {
				runErr = registrationErr
				return
			}
			if store, ok := m.store.(conversation.Store); ok {
				childCtx := ctx
				var complete func(error) error
				if m.suiteScope != nil {
					childCtx, complete, runErr = m.suiteScope(ctx, t.ParentID, t.ChildID)
					if runErr != nil {
						return
					}
				}
				runErr = store.EnsureSubagentConversation(childCtx, t.ChildID, t.ParentID, t.WorkDir, "", nil)
				if complete != nil {
					runErr = errors.Join(runErr, complete(runErr))
				}
				if runErr != nil {
					return
				}
			}
			result.Text, runErr = suite.run(ctx)
			return
		}
		result, runErr = m.execute(ctx, spec)
	}()
	// Constructor/policy failures may happen before the resumed loop produces a
	// result. Keep the committed partial output and cumulative counters visible.
	if spec.Restart != nil && runErr != nil {
		var partial dispatch.Result
		if json.Unmarshal(t.ResultJSON, &partial) == nil {
			if result.Text == "" {
				result.Text = partial.Text
			}
			if result.SubConversationID == "" {
				result.SubConversationID = t.ChildID
			}
			result.InputTokens = max(result.InputTokens, partial.InputTokens)
			result.OutputTokens = max(result.OutputTokens, partial.OutputTokens)
		}
	}
	if spec.SuiteSHA != "" && runErr != nil {
		var reported *suiteFailure
		if !errors.As(runErr, &reported) {
			runErr = suite.setupFailure("Could not prepare verification", runErr)
		}
	}
	m.finish(ctx, t, e, result, runErr)
}
func (m *Manager) finish(ctx context.Context, t conversation.TaskRecord, e *execution, result dispatch.Result, runErr error) {
	t.Status = "completed"
	if runErr != nil {
		t.Status = "failed"
		t.Error = runErr.Error()
	}
	if result.SubConversationID != "" {
		t.ChildID = result.SubConversationID
	}
	result.ClassifyTermination(runErr)
	storage := m.lockTaskStorage()
	defer storage.release()
	if e.budgetFenced {
		// Keep the inactive entry to exclude recovery and inactive Stop. The
		// failed handoff or unknown write lives on its original ticket.
		e.extension = nil
		close(e.done)
		storage.unlock()
		e.finishOperation(runErr)
		return
	}
	// A committed drained pause survives executor cancellation as well as
	// shutdown. Never attempt an ordinary terminal write against safe_paused,
	// or leave a dead waiter available for a later approval to claim running.
	// Explicit stop still owns the terminal transition below.
	if !e.stop && e.extension != nil {
		e.persistErr = nil
		close(e.done)
		delete(m.active, t.ID)
		storage.unlock()
		e.finishOperation(runErr)
		return
	}
	// Serialize explicit stop versus completion; the first terminal write wins.
	if e.stop {
		t.Status = "stopped"
	} else if m.closed.Load() {
		t.Status = "interrupted"
	}
	if t.Status == "stopped" || t.Status == "interrupted" {
		result.Termination = "cancellation"
	}
	t.ResultJSON, _ = json.Marshal(result) // Result contains only JSON-safe fields.
	if t.Status == "interrupted" && t.Error == "" {
		t.Error = "Agent stopped; execution was not replayed. Inspect partial work before retrying."
	}
	e.persistErr = func() error {
		persistCtx, cancel := context.WithTimeout(context.WithoutCancel(ctx), 10*time.Second)
		defer cancel()
		return m.persistTerminal(persistCtx, t, e, &storage.diagnostic)
	}()
	m.completeLocked(ctx, t, e, runErr, storage)
}

// completeLocked releases mu before invoking host lifecycle callbacks. The caller
// retains the exact admission ticket and ownership capability through writeback.
func (m *Manager) completeLocked(ctx context.Context, t conversation.TaskRecord, e *execution, runErr error, storage *taskStorageLock) {
	if e.scope == nil && e.persistErr != nil && e.ticket != nil {
		cause := broker.CauseTerminalStorage
		if errors.Is(e.persistErr, ErrTerminalTransitionRejected) {
			cause = broker.CauseTerminalRejected
		}
		storage.diagnostic, _ = e.ticket.PersistenceFailedDeferred(cause)
	}
	ownedNotify := m.notifyOwned != nil && !m.cutoverLocked(t.ParentID, e.owner)
	notify := m.notify
	var callbackErr error
	// Commit before invoking host scheduling, but keep the same ticket and
	// execution entry until the bridge has succeeded. No manager lock may be
	// held while the callback acquires host lifecycle locks.
	if e.persistErr == nil && (ownedNotify || notify != nil) && e.ticket != nil {
		_ = e.ticket.Advance(broker.CallbackWork)
	}
	if e.persistErr == nil && ownedNotify {
		storage.unlock()
		err := m.notifyOwned(context.WithoutCancel(ctx), e.owner, t.ParentID)
		storage.lock()
		if err != nil {
			callbackErr = fmt.Errorf("task completion callback: %w", err)
			e.persistErr = callbackErr
		}
	}
	if e.persistErr == nil {
		m.signalWaitWakeLocked(t.ParentID)
		delete(m.active, t.ID)
	}
	close(e.done)
	storage.unlock()
	if e.persistErr == nil && notify != nil {
		notify(t.ParentID)
	}
	defer e.finishOperation(runErr)
	defer e.settleHandoff(callbackErr)
	storage.deliver()
}

func (m *Manager) Inspect(ctx context.Context, parent, id string) (conversation.TaskRecord, error) {
	t, err := m.store.GetTask(ctx, parent, id)
	if err != nil {
		return t, err
	}
	if store, ok := m.store.(conversation.TaskEvidenceStore); ok {
		t.Evidence, err = store.TaskEvidence(ctx, parent, id)
	}
	return t, err
}
func (m *Manager) List(ctx context.Context, parent string, limit int) ([]conversation.TaskRecord, error) {
	return m.store.ListTasks(ctx, parent, limit)
}

// PendingBudgetRequestID returns only the currently reviewable request for
// one parent-scoped task. Unlike the review batch, this lookup is not capped.
func (m *Manager) PendingBudgetRequestID(parent, id string) string {
	m.mu.Lock()
	defer m.mu.Unlock()
	e := m.active[id]
	if parent == "" || id == parent || m.closed.Load() || e == nil || e.parent != parent || e.stop || e.budgetFenced {
		return ""
	}
	w := e.extension
	if w == nil || w.ledger.Pending == nil || (w.ctx != nil && w.ctx.Err() != nil) {
		return ""
	}
	return w.ledger.Pending.ID
}

func (m *Manager) Stop(ctx context.Context, parent, id string) (conversation.TaskRecord, error) {
	// A recovered safe pause has no execution entry. Acquire current host
	// authority, not the saved claim nonce, before changing its durable state.
	// Resolve outside mu: host lifecycle resolvers can reenter inspection.
	var ticket *broker.WorkTicket
	var identity broker.Owner
	if m.admission != nil {
		owner, err := m.ownership(ctx, parent)
		if err != nil {
			return conversation.TaskRecord{}, err
		}
		if owner == nil || owner.ConversationID() != parent {
			return conversation.TaskRecord{}, errors.New("task ownership scope mismatch")
		}
		identity = broker.Owner{Conversation: owner.ConversationID(), Host: owner.HostInstance(), Epoch: owner.Epoch()}
		ticket, err = m.admission.AdmitWork(identity, broker.PersistenceWork)
		if err != nil {
			return conversation.TaskRecord{}, err
		}
		ctx = conversation.WithOwnership(ctx, owner)
	}
	storage := m.lockTaskStorage()
	defer storage.release()
	if m.closed.Load() || m.cutoverLocked(parent, identity) {
		storage.unlock()
		if ticket != nil {
			_ = ticket.Complete()
		}
		return conversation.TaskRecord{}, broker.ErrAdmissionClosed
	}
	t, err := m.store.GetTask(ctx, parent, id)
	if err != nil || t.Terminal() || m.active[id] != nil {
		if err == nil {
			if e := m.active[id]; e != nil && !t.Terminal() {
				if e.budgetFenced {
					err = errBudgetUncertain
				} else {
					e.stop = true
					e.cancel()
				}
			}
		}
		storage.unlock()
		if ticket != nil {
			_ = ticket.Complete()
		}
		return t, err
	}
	// FinishTask fences both pending and concurrently claimed pauses. Empty
	// ResultJSON deliberately preserves partial evidence from the pause.
	t.Status = "stopped"
	t.Error = "Task stopped; any saved partial work retained."
	t.ResultJSON = nil
	e := &execution{parent: parent, owner: identity, ticket: ticket, cancel: func() {}, done: make(chan struct{})}
	if err := m.reserveCompletion(e, id); err != nil {
		storage.unlock()
		e.finishOperation(err)
		return t, err
	}
	m.active[id] = e
	// Close must drain this lifecycle write and its completion bridge too, not
	// just goroutines launched by Launch. Add while holding the admission lock.
	m.wg.Add(1)
	defer m.wg.Done()
	if _, typed := m.store.(taskStorageResults); typed {
		e.persistErr = m.persistTerminal(ctx, t, e, &storage.diagnostic)
	} else {
		// Keep the legacy Stop contract: caller context and a bool that
		// confirms this write, not the optional executor finish outcome.
		applied, err := m.store.FinishTask(ctx, t)
		e.persistErr = err
		if !applied && err == nil {
			e.persistErr = ErrTerminalTransitionRejected
		}
	}
	m.completeLocked(ctx, t, e, e.persistErr, storage) // unlocks, delivers the ordinary completion wake
	if e.persistErr != nil {
		return t, e.persistErr
	}
	return m.store.GetTask(ctx, parent, id)
}

// Wait observes; canceling its context never cancels the task itself. When
// another task in the SAME conversation finishes while this wait is
// registered, Wait returns early with conversation.ErrTaskWaitInterrupted and
// the waited task's current nonterminal record, so a foreground turn blocked
// in task_wait can yield to the host's normal completion-boundary machinery
// instead of deferring the sibling completion until the wait deadline or user
// input. The wake is edge-triggered per registration: completions that
// predate the wait stay pending for the turn boundary and never replay into a
// busy loop. The waited task is never touched by this early return.
func (m *Manager) Wait(ctx context.Context, parent, id string) (conversation.TaskRecord, error) {
	m.mu.Lock()
	// Register the wake before reading task state: run() signals waiters under
	// the same lock, so any completion whose bookkeeping happens after this
	// point is guaranteed to wake this waiter, even when it races the reads
	// below.
	wake := m.registerWaitWakeLocked(parent)
	defer m.unregisterWaitWake(parent, wake)
	t, err := m.store.GetTask(ctx, parent, id)
	if err != nil {
		m.mu.Unlock()
		return t, err
	}
	e := m.active[id]
	if e != nil && e.budgetFenced {
		m.mu.Unlock()
		return t, errBudgetUncertain
	}
	m.mu.Unlock()
	if e != nil {
		select {
		case <-ctx.Done():
			return t, ctx.Err()
		case <-wake:
			// A sibling wake can race the target's failed terminal write.
			// Preserve that failure regardless of which ready channel won.
			select {
			case <-e.done:
				if e.budgetFenced {
					return t, errBudgetUncertain
				}
				if e.persistErr != nil {
					return t, fmt.Errorf("complete task outcome: %w", e.persistErr)
				}
			default:
			}
			// A same-chat sibling finished while this wait was registered.
			// Re-read the record so the caller sees an accurate status. If the
			// waited task itself finished in the same window, return its real
			// terminal record with no error.
			current, gerr := m.store.GetTask(ctx, parent, id)
			if gerr != nil {
				return t, gerr
			}
			if current.Terminal() {
				return current, nil
			}
			return current, conversation.ErrTaskWaitInterrupted
		case <-e.done:
		}
		if e.budgetFenced {
			return t, errBudgetUncertain
		}
		if e.persistErr != nil {
			return t, fmt.Errorf("complete task outcome: %w", e.persistErr)
		}
	}
	return m.store.GetTask(ctx, parent, id)
}

// registerWaitWakeLocked adds a one-shot wake channel for parent and returns
// it. Callers must hold m.mu.
func (m *Manager) registerWaitWakeLocked(parent string) chan struct{} {
	wake := make(chan struct{}, 1)
	if parent != "" {
		m.waitWake[parent] = append(m.waitWake[parent], wake)
	}
	return wake
}

// unregisterWaitWake removes a wake registration once its wait returns.
func (m *Manager) unregisterWaitWake(parent string, wake chan struct{}) {
	m.mu.Lock()
	defer m.mu.Unlock()
	if parent == "" {
		return
	}
	chans := m.waitWake[parent]
	for i, ch := range chans {
		if ch == wake {
			m.waitWake[parent] = append(chans[:i], chans[i+1:]...)
			break
		}
	}
	if len(m.waitWake[parent]) == 0 {
		delete(m.waitWake, parent)
	}
}

// signalWaitWakeLocked wakes every waiter registered for parent. The buffered
// one-shot channels keep this nonblocking; each waiter observes at most one
// completion per registration. Callers must hold m.mu.
func (m *Manager) signalWaitWakeLocked(parent string) {
	for _, wake := range m.waitWake[parent] {
		select {
		case wake <- struct{}{}:
		default:
		}
	}
	if _, ok := m.waitWake[parent]; ok {
		m.waitWake[parent] = nil
	}
}

// UnresolvedTerminalOutcomes returns a snapshot of failed or rejected terminal
// writes or completion callback errors for parent (empty selects all conversations).
// These outcomes block
// safe ownership release even after execution has stopped. No automatic retry
// or clearing is performed: resolving them requires durable ownership evidence.
// An empty result is not a full quiescence check; running work, admissions and
// completion callbacks must also be drained by the ownership integration.
func (m *Manager) UnresolvedTerminalOutcomes(parent string) map[string]error {
	m.mu.Lock()
	defer m.mu.Unlock()
	out := make(map[string]error)
	for id, e := range m.active {
		if e.persistErr != nil && (parent == "" || e.parent == parent) {
			out[id] = e.persistErr
		}
	}
	return out
}

// Close stops host-owned execution; it does not replay or wait without bounds.
// Success only means goroutines drained, not durable quiescence; callers must
// also account for admission obligations and UnresolvedTerminalOutcomes before releasing ownership.
// The caller must keep persistence open until this returns successfully.
// Fence closes launch admission without cancelling or dropping active authority.
func (m *Manager) Fence() {
	m.closed.Store(true)
}

func (m *Manager) Close(ctx context.Context) error {
	m.mu.Lock()
	m.closed.Store(true)
	m.cancel()
	m.mu.Unlock()
	done := make(chan struct{})
	go func() { m.wg.Wait(); close(done) }()
	select {
	case <-ctx.Done():
		return ctx.Err()
	case <-done:
		return nil
	}
}
