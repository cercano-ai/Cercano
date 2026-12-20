package broker

import (
	"crypto/rand"
	"encoding/hex"
	"errors"
	"sync"
	"time"
)

var (
	ErrAdmissionClosed       = errors.New("admission closed")
	ErrAdmissionBusy         = errors.New("retained sessions or work prevent transition")
	ErrAdmissionStale        = errors.New("unknown or stale ownership or ticket")
	ErrAttachmentEligibility = errors.New("requester is not the sole attachment")
	ErrTerminalRevoked       = errors.New("client attachment replaced; reopen explicitly to take over")
	ErrTerminalNotAttached   = errors.New("requester terminal is not attached")
)

// Owner is a durable ownership identity, never a Broker turn generation.
type Owner struct{ Conversation, Host, Epoch string }

// WorkKind includes accepted tasks, even when they are not currently executing.
type WorkKind uint8

const (
	ForegroundWork WorkKind = iota + 1
	TaskAcceptanceWork
	TaskExecutionWork
	CallbackWork
	PersistenceWork
)

func validWork(k WorkKind) bool { return k >= ForegroundWork && k <= PersistenceWork }

type admissionSession struct {
	owner          Owner
	cutover        chan struct{}
	closed         bool
	draining       bool
	terminalDrain  bool
	closure        *Closure
	attachments    map[*Attachment]bool
	terminals      map[string]int
	activeTerminal string
	viewerEnd      chan struct{}
	viewerLifetime string
	revoked        map[string]bool
	work           map[*WorkTicket]bool
}

// Admission is local accounting adjacent to Broker, not an ownership authority.
// Existing Broker methods do not implicitly participate: callers must hold tickets
// across all work, including accepted tasks and continuations. No method cancels
// work or acquires/releases an OS lock. Drain notifications run asynchronously
// outside accounting and caller locks.
//
// Lock ordering: mu is a leaf lock. No store, Broker, transport, or caller code is
// invoked while held. Perform durable transitions and OS-lock operations outside
// these methods. The server/store layer must validate durable epochs and retain
// the source OS lock throughout a closed-admission transition.
// The zero value is not usable; construct one per exact host instance.
type Admission struct {
	mu                 sync.Mutex
	host               string
	retired            bool
	sessions           map[string]*admissionSession
	seen               map[Owner]bool
	hostWork           map[*WorkTicket]bool
	incoming           map[IncomingHandover]bool
	diagnosticSequence uint64
	diagnosticEvents   []DiagnosticEvent
	diagnosticObserver func(DiagnosticEvent)
	diagnosticDelivery DiagnosticDeliveryReader
}

func NewAdmission(host string) *Admission {
	if host == "" {
		panic("empty admission host")
	}
	return &Admission{host: host, sessions: make(map[string]*admissionSession), seen: make(map[Owner]bool), hostWork: make(map[*WorkTicket]bool), incoming: make(map[IncomingHandover]bool)}
}

// RegisterOwner records a successfully committed acquisition. Acquisition must
// first be protected from retirement with a host work ticket; keep it until this
// registration completes. Epoch freshness is also enforced by the durable store.
func (a *Admission) RegisterOwner(o Owner) error {
	a.mu.Lock()
	defer a.mu.Unlock()
	return a.registerLocked(o)
}
func (a *Admission) registerLocked(o Owner) error {
	if a.retired {
		return ErrAdmissionClosed
	}
	if o.Host != a.host || o.Conversation == "" || o.Epoch == "" || a.seen[o] {
		return ErrAdmissionStale
	}
	if a.sessions[o.Conversation] != nil {
		return ErrAdmissionBusy
	}
	a.sessions[o.Conversation] = &admissionSession{owner: o, cutover: make(chan struct{}), terminals: make(map[string]int), revoked: make(map[string]bool), attachments: make(map[*Attachment]bool), work: make(map[*WorkTicket]bool)}
	a.seen[o] = true
	return nil
}
func (a *Admission) sessionLocked(o Owner) *admissionSession {
	s := a.sessions[o.Conversation]
	if s == nil || s.owner != o {
		return nil
	}
	return s
}

// CheckRetained reports a point-in-time snapshot for the exact owner. It does
// not register ownership, attach a client, or admit work. Open is true only for
// a retained session whose admission and host are both open.
func (a *Admission) CheckRetained(o Owner) (retired, retained, open bool) {
	a.mu.Lock()
	defer a.mu.Unlock()
	s := a.sessionLocked(o)
	return a.retired, s != nil, !a.retired && s != nil && !s.closed
}

// Attachment is epoch-bound. Detach is transport cleanup, never session release.
type Attachment struct {
	a        *Admission
	s        *admissionSession
	terminal string
	revoked  chan struct{}
}

// Revoked closes only on explicit takeover, never on ordinary disconnect.
func (t *Attachment) Revoked() <-chan struct{} { return t.revoked }

// Cutover signals destructive server cutover, not non-destructive terminal takeover.
func (t *Attachment) Cutover() <-chan struct{} { return t.s.cutover }

type TerminalConflictError struct{ Current string }

func (e *TerminalConflictError) Error() string { return "conversation is open in another client" }

func (a *Admission) AttachOwner(o Owner) (*Attachment, error) {
	return a.attachTerminal(o, "")
}

// AttachTerminal adds one stream reference to an exact epoch-bound terminal.
func (a *Admission) AttachTerminal(o Owner, id string) (*Attachment, error) {
	if id == "" {
		return nil, ErrAdmissionStale
	}
	return a.attachTerminal(o, id)
}
func (a *Admission) attachTerminal(o Owner, id string) (*Attachment, error) {
	a.mu.Lock()
	defer a.mu.Unlock()
	return a.attachTerminalLocked(o, id)
}
func (a *Admission) attachTerminalLocked(o Owner, id string) (*Attachment, error) {
	s := a.sessionLocked(o)
	if s == nil {
		return nil, ErrAdmissionStale
	}
	if a.retired || s.closed {
		return nil, ErrAdmissionClosed
	}
	if id != "" {
		if s.revoked[id] {
			return nil, ErrTerminalRevoked
		}
		if s.activeTerminal != "" && s.activeTerminal != id {
			return nil, &TerminalConflictError{Current: s.activeTerminal}
		}
		s.activeTerminal = id
	}
	t := &Attachment{a: a, s: s, terminal: id, revoked: make(chan struct{})}
	if id != "" {
		s.terminals[id]++
	}
	s.attachments[t] = true
	return t, nil
}

// TakeoverTerminal replaces exactly the client shown in the confirmation.
// Work tickets and durable ownership are untouched. Revoked IDs are tombstoned
// for this ownership epoch, including after all their transport streams close.
func (a *Admission) TakeoverTerminal(o Owner, id, expected string) (*Attachment, error) {
	a.mu.Lock()
	defer a.mu.Unlock()
	s := a.sessionLocked(o)
	if s == nil {
		return nil, ErrAdmissionStale
	}
	if s.closed || a.retired {
		return nil, ErrAdmissionClosed
	}
	if id == "" || s.revoked[id] {
		return nil, ErrTerminalRevoked
	}
	if expected == "" || s.activeTerminal != expected || id == expected {
		return nil, &TerminalConflictError{Current: s.activeTerminal}
	}
	s.endViewersLocked()
	s.revoked[expected] = true
	for t := range s.attachments {
		if t.terminal == expected {
			close(t.revoked)
			delete(s.attachments, t)
		}
	}
	delete(s.terminals, expected)
	s.activeTerminal = id
	return a.attachTerminalLocked(o, id)
}

// CheckTerminal fences reconnect even when there are no remaining stream refs.
func (a *Admission) CheckTerminal(o Owner, id string) error {
	a.mu.Lock()
	defer a.mu.Unlock()
	s := a.sessionLocked(o)
	if s == nil {
		return ErrAdmissionStale
	}
	if s.revoked[id] {
		return ErrTerminalRevoked
	}
	return nil
}

func (t *Attachment) Detach() {
	t.a.mu.Lock()
	defer t.a.mu.Unlock()
	if !t.s.attachments[t] {
		return
	}
	delete(t.s.attachments, t)
	if t.terminal != "" {
		t.s.terminals[t.terminal]--
		if t.s.terminals[t.terminal] == 0 {
			delete(t.s.terminals, t.terminal)
			if t.s.activeTerminal == t.terminal {
				t.s.endViewersLocked()
				t.s.activeTerminal = ""
			}
		}
	}
}

// WorkTicket remains live until Complete succeeds. Do not complete on transport
// timeout or context cancellation while execution, effects or writeback remain.
// Advance bridges acceptance/execution/callback/persistence without an idle gap.
// Tickets must not be copied.
type WorkTicket struct {
	a          *Admission
	s          *admissionSession
	kind       WorkKind
	unresolved bool
	done       bool
	diagnostic TicketDiagnostic
	scope      *OperationScope // opt-in; all scope state is guarded by a.mu
}

func (a *Admission) AdmitWork(o Owner, k WorkKind) (*WorkTicket, error) {
	a.mu.Lock()
	defer a.mu.Unlock()
	s := a.sessionLocked(o)
	if s == nil {
		return nil, ErrAdmissionStale
	}
	if a.retired || (s.closed && (!s.draining || k == ForegroundWork || len(s.work) == 0)) {
		return nil, ErrAdmissionClosed
	}
	return a.ticketLocked(s, k)
}

// AdmitHostWork fences acquisition and other non-session lifecycle activity.
// For release/handover, callers must acquire a lifecycle ticket before starting
// the transition and hold it through the durable release/reservation commit,
// Closure.Relinquished, OS unlock, and all cleanup. Only then call Complete:
// removing the session alone does not mean the host is safe to retire.
func (a *Admission) AdmitHostWork(k WorkKind) (*WorkTicket, error) {
	a.mu.Lock()
	defer a.mu.Unlock()
	if a.retired {
		return nil, ErrAdmissionClosed
	}
	return a.ticketLocked(nil, k)
}
func (a *Admission) ticketLocked(s *admissionSession, k WorkKind) (*WorkTicket, error) {
	if !validWork(k) {
		return nil, ErrAdmissionStale
	}
	t := &WorkTicket{a: a, s: s, kind: k}
	t.diagnostic = TicketDiagnostic{ID: a.nextDiagnosticIDLocked(), OriginalOwner: Owner{Host: a.host}, Created: time.Now().UTC(), Producer: diagnosticCallsite(2), InitialKind: k}
	if s != nil {
		t.diagnostic.OriginalOwner = s.owner
	}
	if s == nil {
		a.hostWork[t] = true
	} else {
		s.work[t] = true
	}
	return t, nil
}
func (t *WorkTicket) Advance(k WorkKind) error {
	t.a.mu.Lock()
	defer t.a.mu.Unlock()
	if t.done || !validWork(k) {
		return ErrAdmissionStale
	}
	if t.uncertainLocked() {
		return ErrAdmissionBusy
	}
	t.kind = k
	return nil
}

// PersistenceFailed retains an unresolved blocker even after execution ends.
func (t *WorkTicket) PersistenceFailed(cause ...FailureCause) error {
	deliver, err := t.persistenceFailed(cause...)
	if deliver != nil {
		deliver()
	}
	return err
}

// PersistenceFailedDeferred records the same legacy blocker, but like
// WriteAttempt.RecordDeferred leaves diagnostic delivery to the caller after
// releasing its locks. A non-nil delivery must run once.
func (t *WorkTicket) PersistenceFailedDeferred(cause ...FailureCause) (func(), error) {
	return t.persistenceFailed(cause...)
}

func (t *WorkTicket) persistenceFailed(cause ...FailureCause) (func(), error) {
	t.a.mu.Lock()
	defer t.a.mu.Unlock()
	// A scoped ticket should report through its scope, but a legacy report on
	// it is still recorded: dropping it would let the scope complete the ticket.
	if t.done || (t.kind != PersistenceWork && t.scope == nil) {
		return nil, ErrAdmissionStale
	}
	if !t.unresolved {
		if t.diagnostic.FirstUnresolvedReason == "" {
			t.diagnostic.FirstUnresolvedSource = diagnosticCallsite(2) // caller of either reporting method
			t.diagnostic.FirstUnresolvedReason = CauseUnknown
			if len(cause) > 0 {
				t.diagnostic.FirstUnresolvedReason = SafeFailureCause(cause[0])
			}
		}
		if t.diagnostic.FirstFailure.At.IsZero() {
			t.diagnostic.FirstFailure = FailureDiagnostic{At: time.Now().UTC(), Phase: PhaseUnknown, Category: t.diagnostic.FirstUnresolvedReason, Mutation: MutationUnknown}
		}
		t.unresolved = true
		event := t.a.ticketEventLocked(t, "persistence_unresolved")
		if observer := t.a.diagnosticObserver; observer != nil {
			return func() { observer(*event) }, nil
		}
	}
	return nil, nil
}

// ResolvePersistence is explicit acknowledgement of a reconciled durable outcome,
// not a retry timer. The caller must establish that outcome in the store first.
func (t *WorkTicket) ResolvePersistence() error {
	t.a.mu.Lock()
	var event *DiagnosticEvent
	defer func() {
		observer := t.a.diagnosticObserver
		t.a.mu.Unlock()
		if event != nil && observer != nil {
			observer(*event)
		}
	}()
	if t.done || t.scope != nil || t.kind != PersistenceWork {
		return ErrAdmissionStale
	}
	if t.unresolved {
		t.unresolved = false
		event = t.a.ticketEventLocked(t, "persistence_resolved")
	}
	return nil
}
func (t *WorkTicket) liveLocked() bool {
	if t.done {
		return false
	}
	if t.s == nil {
		return t.a.hostWork[t]
	}
	return t.a.sessionLocked(t.s.owner) == t.s && t.s.work[t]
}

func (a *Admission) unlockAndNotify(notify *func()) {
	a.mu.Unlock()
	if *notify != nil {
		go (*notify)()
	}
}

func (t *WorkTicket) Complete() error {
	t.a.mu.Lock()
	var notify func()
	defer t.a.unlockAndNotify(&notify)
	if !t.liveLocked() {
		return ErrAdmissionStale
	}
	if t.unresolved || t.scope != nil {
		return ErrAdmissionBusy
	}
	notify = t.completeLocked()
	return nil
}

// completeLocked removes an exact live ticket whose obligations have settled.
// The caller dispatches any drain notification after dropping a.mu.
func (t *WorkTicket) completeLocked() func() {
	t.done = true
	if t.s == nil {
		delete(t.a.hostWork, t)
	} else {
		delete(t.s.work, t)
		if len(t.s.work) == 0 && t.s.closure != nil {
			notify := t.s.closure.onDrained
			t.s.closure.onDrained = nil
			return notify
		}
	}
	return nil
}

// Closure reserves readiness for either explicit release or handover. It is not
// evidence of durable relinquishment. An uncertain commit must leave it closed.
// Only the exact active handle may finish the closure; copies are stale.
type Closure struct {
	a               *Admission
	s               *admissionSession
	done            bool
	onDrained       func()
	notificationSet bool
	diagnostic      ClosureDiagnostic
}

// CloseOwner atomically closes admission, checks requester eligibility and all
// work. A nil requester requires a disconnected session; otherwise it must be
// the sole live attachment. Refusal reopens admission without cancelling work.
func (a *Admission) CloseOwner(o Owner, requester *Attachment) (*Closure, error) {
	a.mu.Lock()
	defer a.mu.Unlock()
	return a.closeOwnerLocked(o, requester)
}

// CloseTerminal resolves the live requester and closes admission under one lock.
// Empty id denotes management, permitted only without any live stream refs.
func (a *Admission) CloseTerminal(o Owner, id string) (*Closure, error) {
	a.mu.Lock()
	defer a.mu.Unlock()
	var requester *Attachment
	if id != "" {
		s := a.sessionLocked(o)
		if s == nil {
			return nil, ErrAdmissionStale
		}
		for t := range s.attachments {
			if t.terminal == id {
				requester = t
				break
			}
		}
		if requester == nil {
			return nil, ErrTerminalNotAttached
		}
	}
	return a.closeOwnerLocked(o, requester)
}

// DrainTerminal accepts an explicit terminal close without cancelling existing
// work. Exact-owner non-foreground continuations may extend live accounting;
// once it reaches zero no new work may race the durable release.
func (a *Admission) DrainTerminal(o Owner, id string) (*Closure, error) {
	a.mu.Lock()
	defer a.mu.Unlock()
	s := a.sessionLocked(o)
	if s == nil {
		return nil, ErrAdmissionStale
	}
	if s.closed || a.retired {
		return nil, ErrAdmissionClosed
	}
	if id == "" || s.terminals[id] == 0 {
		return nil, ErrTerminalNotAttached
	}
	for t := range s.attachments {
		if t.terminal != id {
			return nil, ErrAttachmentEligibility
		}
	}
	s.closed, s.draining, s.terminalDrain = true, true, true
	// Explicit close releases this terminal's attachment, unlike disconnect.
	clear(s.attachments)
	clear(s.terminals)
	c := a.closureLocked(s, "terminal_drain")
	s.closure = c
	return c, nil
}

// DrainDisconnected closes exact-owner admission only when no attachment remains.
// Unlike DrainTerminal it never clears attachments: a concurrent attach either
// wins and prevents draining, or loses to the closed admission fence. Callers
// must establish actual client disconnection independently of observer streams.
// Accepted work and unresolved persistence continue to block durable release.
func (a *Admission) DrainDisconnected(o Owner) (*Closure, error) {
	a.mu.Lock()
	defer a.mu.Unlock()
	s := a.sessionLocked(o)
	if s == nil {
		return nil, ErrAdmissionStale
	}
	if s.closed || a.retired {
		return nil, ErrAdmissionClosed
	}
	if len(s.attachments) != 0 {
		return nil, ErrAttachmentEligibility
	}
	s.closed, s.draining = true, true
	c := a.closureLocked(s, "disconnected_drain")
	s.closure = c
	return c, nil
}

// Drained is stable once a draining session reaches zero: admission cannot restart.
func (c *Closure) Drained() bool {
	c.a.mu.Lock()
	defer c.a.mu.Unlock()
	return !c.done && c.s.draining && len(c.s.work) == 0
}

// WhenDrained installs the one-shot completion notification. It never calls
// caller code inline: completion may itself run under a lifecycle lock.
func (c *Closure) WhenDrained(notify func()) error {
	c.a.mu.Lock()
	ready := false
	defer func() {
		c.a.mu.Unlock()
		if ready {
			go notify()
		}
	}()
	if c.done || !c.s.draining || c.s.closure != c || c.notificationSet || notify == nil {
		return ErrAdmissionStale
	}
	c.notificationSet = true
	if len(c.s.work) == 0 {
		ready = true
	} else {
		c.onDrained = notify
	}
	return nil
}

// ValidateTerminal checks pane identity without enrolling a stream.
func (a *Admission) ValidateTerminal(o Owner, id string) error {
	a.mu.Lock()
	defer a.mu.Unlock()
	s := a.sessionLocked(o)
	if s == nil {
		return ErrAdmissionStale
	}
	if s.closed || a.retired {
		return ErrAdmissionClosed
	}
	if id == "" || s.terminals[id] == 0 {
		return ErrTerminalNotAttached
	}
	return nil
}
func (a *Admission) closeOwnerLocked(o Owner, requester *Attachment) (*Closure, error) {
	s := a.sessionLocked(o)
	if s == nil {
		return nil, ErrAdmissionStale
	}
	if s.closed || a.retired {
		return nil, ErrAdmissionClosed
	}
	s.closed = true
	eligible := len(s.attachments) == 0 && requester == nil
	if requester != nil {
		eligible = s.attachments[requester]
		for t := range s.attachments {
			if t != requester && (requester.terminal == "" || t.terminal != requester.terminal) {
				eligible = false
			}
		}
	}
	if !eligible {
		s.closed = false
		return nil, ErrAttachmentEligibility
	}
	if len(s.work) != 0 {
		s.closed = false
		return nil, ErrAdmissionBusy
	}
	c := a.closureLocked(s, "quiescent_close")
	s.closure = c
	return c, nil
}

// Reopen is allowed only after the caller confirms durable ownership is unchanged.
// Never call it after committed relinquishment or an uncertain commit result.
func (c *Closure) Reopen() error { return c.finish(false) }

// Relinquished records a confirmed conditional durable release/reservation commit.
// The caller, not this method, remains responsible for releasing the OS lock
// and must retain an AdmitHostWork ticket through that unlock and cleanup.
func (c *Closure) Relinquished() error { return c.finish(true) }
func (c *Closure) finish(relinquished bool) error {
	c.a.mu.Lock()
	defer c.a.mu.Unlock()
	if c.done || c.a.sessionLocked(c.s.owner) != c.s || c.s.closure != c {
		return ErrAdmissionStale
	}
	if relinquished && len(c.s.work) != 0 {
		return ErrAdmissionBusy
	}
	c.done = true
	state := "reopened"
	if relinquished {
		state = "relinquished"
	}
	c.diagnostic.State = state
	c.a.recordDiagnosticLocked(DiagnosticEvent{Transition: state, Closure: &c.diagnostic})
	c.s.closure = nil
	if relinquished {
		delete(c.a.sessions, c.s.owner.Conversation)
	} else {
		c.s.closed = false
		c.s.draining = false
	}
	return nil
}

// IncomingHandover is exact-instance participation, not an endpoint/build alias.
type IncomingHandover struct{ Conversation, SourceHost, SourceEpoch, HandoverID, DestinationHost string }

// AcceptIncoming must precede source reservation. Participation survives timeout,
// disconnect and retries; there is deliberately no transport-driven release API.
func (a *Admission) AcceptIncoming(h IncomingHandover) error {
	a.mu.Lock()
	defer a.mu.Unlock()
	if a.retired {
		return ErrAdmissionClosed
	}
	if h.Conversation == "" || h.SourceHost == "" || h.SourceEpoch == "" || h.HandoverID == "" || h.DestinationHost != a.host {
		return ErrAdmissionStale
	}
	a.incoming[h] = true
	return nil
}

// AcquiredIncoming atomically replaces participation with retained ownership,
// after the store has consumed this exact reservation with a fresh durable epoch.
func (a *Admission) AcquiredIncoming(h IncomingHandover, o Owner) error {
	a.mu.Lock()
	defer a.mu.Unlock()
	if !a.incoming[h] || o.Conversation != h.Conversation {
		return ErrAdmissionStale
	}
	if err := a.registerLocked(o); err != nil {
		return err
	}
	delete(a.incoming, h)
	return nil
}

// ResolveIncomingDurably removes only the exact participation after the caller
// proves no pending reservation/claim/callback remains (including in-flight source
// negotiation). Timeout, disconnect, or a missing record alone is not such proof.
func (a *Admission) ResolveIncomingDurably(h IncomingHandover) error {
	a.mu.Lock()
	defer a.mu.Unlock()
	if !a.incoming[h] {
		return ErrAdmissionStale
	}
	delete(a.incoming, h)
	return nil
}

// Retire atomically fences acquisition, attachment and destination acceptance,
// checks readiness and either commits local retirement or reversibly refuses.
// It performs no shutdown, cancellation, bulk release or backend operation.
func (a *Admission) Retire() error {
	a.mu.Lock()
	defer a.mu.Unlock()
	if a.retired {
		return ErrAdmissionClosed
	}
	a.retired = true
	if len(a.sessions) != 0 || len(a.hostWork) != 0 || len(a.incoming) != 0 {
		a.retired = false
		return ErrAdmissionBusy
	}
	return nil
}

// HasAttachments reports host-wide attachment accounting. Callers coordinating
// a multi-owner drain must serialize enrollment across this check and closure.
func (a *Admission) HasAttachments() bool {
	a.mu.Lock()
	defer a.mu.Unlock()
	for _, s := range a.sessions {
		if len(s.attachments) != 0 {
			return true
		}
	}
	return false
}

// ReplyViewerLifetime returns the end signal and continuity ID for an eligible
// viewer, never an attachment or work ticket. Even a same-ID reconnect after
// last detach starts a different lifetime.
func (a *Admission) ReplyViewerLifetime(o Owner, viewer string) (end <-chan struct{}, id string) {
	a.mu.Lock()
	defer a.mu.Unlock()
	s := a.sessionLocked(o)
	if s == nil || a.retired || s.closed || viewer == "" || s.revoked[viewer] || s.activeTerminal == "" || s.activeTerminal == viewer || s.terminals[s.activeTerminal] == 0 {
		return nil, ""
	}
	if s.viewerEnd == nil {
		var idBytes [16]byte
		rand.Read(idBytes[:])
		s.viewerLifetime = hex.EncodeToString(idBytes[:])
		s.viewerEnd = make(chan struct{})
	}
	return s.viewerEnd, s.viewerLifetime
}

func (s *admissionSession) endViewersLocked() {
	if s.viewerEnd != nil {
		close(s.viewerEnd)
		s.viewerEnd = nil
		s.viewerLifetime = ""
	}
}
