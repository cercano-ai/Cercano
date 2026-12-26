// Package broker is a transport-independent, observation-only runtime core.
package broker

import (
	"context"
	"errors"
	"fmt"
	"io"
	"sync"
	"time"

	"cercano/source/computeruse/authorization"
	pb "cercano/source/computeruse/gen/development"
	"cercano/source/computeruse/identity"
	"cercano/source/computeruse/payloads"
)

var (
	ErrIncompatible = errors.New("broker: incompatible development contract")
	ErrDraining     = errors.New("broker: draining")
	ErrDenied       = errors.New("broker: denied or detached")
	ErrCapacity     = errors.New("broker: capacity exhausted")
	ErrInvalid      = errors.New("broker: invalid argument")
	ErrUnavailable  = errors.New("broker: unavailable")
)

// Request contains no caller identity or authorization assertions. Target is
// transient sensitive input, never copied into an operation record.
type Request struct{ Target string }

func (Request) Format(s fmt.State, _ rune) { _, _ = io.WriteString(s, "broker.Request{redacted}") }

// Authority is supplied ONLY by trusted composition, never by a wire decoder.
// Snapshot runs under the core lock and must not block or reenter the core.
// All changes affecting snapshots must be serialized through ChangeBatch (or Change for one affected attachment).
type Authority interface {
	Snapshot(Request) authorization.Input
}

// Backend owns transient buffers until Observe returns; it must not retain them.
// The returned envelope is the only retained payload (image, metadata,
// accessibility tree). Errors are discarded, never recorded or returned raw.
// A successful return describes an observation, not a verified native effect.
type Backend interface {
	Observe(context.Context, Request) ([]byte, error)
}

type Limits struct {
	Attachments, Operations, OperationsPerAttachment int
	DetailRetention                                  time.Duration
	// Both zero disables leases. Otherwise trusted composition must explicitly
	// choose positive bounds with LeaseDuration <= LeaseMaxTenure.
	LeaseDuration, LeaseMaxTenure time.Duration
	// Both zero disables the private click-capture seam. Otherwise both are
	// positive: lifetime ID fences per Core, and bytes per ID or session label.
	ClickCaptures, ClickCaptureLabelBytes int
}

type Status uint8

const (
	Admitted Status = iota + 1
	Dispatched
	Observed
	Unknown
	NotDispatched
	Expired
)

type record struct {
	status   Status
	cancel   context.CancelFunc
	timer    payloads.Timer
	deadline time.Time
}

// Attachment is an opaque in-process capability, not a transport credential.
// Detached attachments and operation fences are never removed in this runtime.
type Attachment struct {
	core       *Core
	client, id [32]byte
	authority  Authority
	active     bool
	records    map[[32]byte]*record
}

func (Attachment) Format(s fmt.State, _ rune) {
	_, _ = io.WriteString(s, "broker.Attachment{redacted}")
}

// Ticket is single-use admission, including a transient request. Callers must
// release it after Dispatch or cancellation; it is not retained by Core.
type Ticket struct {
	attachment *Attachment
	id         [32]byte
	request    Request
}

func (Ticket) Format(s fmt.State, _ rune) { _, _ = io.WriteString(s, "broker.Ticket{redacted}") }

// Core is pointer-backed so value formatting never copies a mutex. Use New.
type Core struct{ *state }

type state struct {
	expectedFingerprint string
	runtime             payloads.Runtime
	mu                  sync.Mutex
	limits              Limits
	readiness           ReadinessSource
	backend             Backend
	payloads            *payloads.Store
	attachments         map[*Attachment]bool
	operations          int
	next                uint64
	activeAttachments   int
	executions          int
	lease               *leaseRecord
	clickCaptures       map[[32]byte]*liveClickCapture // nil value is a permanent fence
	blockers            LifecycleBlockers
	idleSince           time.Time
	idleEligible        bool
	draining            bool
}

func (Core) Format(s fmt.State, _ rune) { _, _ = io.WriteString(s, "broker.Core{redacted}") }

// New takes an exclusive-use payload store. Composition owns its Close lifecycle.
func New(l Limits, backend Backend, store *payloads.Store) (*Core, error) {
	return NewWithRuntime(l, backend, store, nil)
}

type systemRuntime struct{}

func (systemRuntime) Now() time.Time                                     { return time.Now() }
func (systemRuntime) AfterFunc(d time.Duration, f func()) payloads.Timer { return time.AfterFunc(d, f) }

// NewWithRuntime accepts an optional trusted clock/scheduler with the same contract
// as payloads.Runtime; its methods must not reenter Core. Nil uses Go time.
func NewWithRuntime(l Limits, backend Backend, store *payloads.Store, runtime payloads.Runtime) (*Core, error) {
	return NewWithReadiness(l, backend, store, runtime, nil)
}

// NewWithReadiness injects an optional trusted, memory-only readiness source.
func NewWithReadiness(l Limits, backend Backend, store *payloads.Store, runtime payloads.Runtime, source ReadinessSource) (*Core, error) {
	if l.Attachments <= 0 || l.Operations <= 0 || l.OperationsPerAttachment <= 0 || l.DetailRetention <= 0 || l.DetailRetention > 24*time.Hour || backend == nil || store == nil {
		return nil, ErrInvalid
	}
	if l.LeaseDuration < 0 || l.LeaseMaxTenure < 0 || (l.LeaseDuration == 0) != (l.LeaseMaxTenure == 0) || l.LeaseDuration > l.LeaseMaxTenure {
		return nil, ErrInvalid
	}
	if l.ClickCaptures < 0 || l.ClickCaptureLabelBytes < 0 || (l.ClickCaptures == 0) != (l.ClickCaptureLabelBytes == 0) {
		return nil, ErrInvalid
	}
	if runtime == nil {
		runtime = systemRuntime{}
	}
	expected, err := identity.Expected()
	if err != nil {
		return nil, ErrIncompatible
	}
	return &Core{&state{expectedFingerprint: expected.GetSourceBundleSha256(), runtime: runtime, readiness: source, limits: l, backend: backend, payloads: store, attachments: make(map[*Attachment]bool)}}, nil
}

// Attach is a trusted composition API. Client is an opaque quota key, not a
// claimed identity. Authentication and mapping belong to the caller. Peer metadata
// must be bound to that authenticated connection by trusted composition, not
// sourced from authority snapshots or observation request labels. It grants no
// authority; build labels are diagnostic only. No peer metadata is retained.
func (c *Core) Attach(client [32]byte, authority Authority, peer *pb.DevelopmentIdentity) (*Attachment, error) {
	if identity.Validate(peer, c.expectedFingerprint) != nil {
		return nil, ErrIncompatible
	}
	c.mu.Lock()
	defer c.mu.Unlock()
	if c.draining {
		return nil, ErrDraining
	}
	if client == ([32]byte{}) || authority == nil {
		return nil, ErrInvalid
	}
	if len(c.attachments) >= c.limits.Attachments {
		return nil, ErrCapacity
	}
	c.next++
	var id [32]byte
	for i := 0; i < 8; i++ {
		id[i] = byte(c.next >> (8 * i))
	}
	a := &Attachment{core: c, client: client, id: id, authority: authority, active: true, records: make(map[[32]byte]*record)}
	c.attachments[a] = true
	c.activeAttachments++
	c.updateIdle()
	return a, nil
}
func (c *Core) active(a *Attachment) bool { return a != nil && c.attachments[a] && a.active }
func allowed(a *Attachment, r Request) bool {
	in := a.authority.Snapshot(r)
	in.Requested = authorization.ScreenObservation
	return authorization.Evaluate(in).Allowed == authorization.ScreenObservation
}
func key(a *Attachment, id [32]byte) payloads.Key {
	return payloads.Key{Client: a.client, Attachment: a.id, Operation: id}
}

// Admit reserves a permanent replay fence before any backend dispatch. A duplicate
// returns its static status and no ticket, even after ACK or detail expiry.
func (c *Core) Admit(a *Attachment, id [32]byte, req Request) (*Ticket, Status, error) {
	c.mu.Lock()
	defer c.mu.Unlock()
	if c.draining {
		return nil, 0, ErrDraining
	}
	if !c.active(a) {
		return nil, 0, ErrDenied
	}
	if id == ([32]byte{}) {
		return nil, 0, ErrInvalid
	}
	if r := a.records[id]; r != nil {
		return nil, c.status(r), nil
	}
	if !allowed(a, req) {
		return nil, 0, ErrDenied
	}
	if c.operations >= c.limits.Operations || len(a.records) >= c.limits.OperationsPerAttachment {
		return nil, 0, ErrCapacity
	}
	a.records[id] = &record{status: Admitted}
	c.operations++
	return &Ticket{attachment: a, id: id, request: req}, Admitted, nil
}
func (c *Core) terminal(r *record, status Status) {
	r.status = status
	if r.cancel != nil {
		r.cancel()
		r.cancel = nil
	}
	r.deadline = c.runtime.Now().Add(c.limits.DetailRetention)
	c.schedule(r)
}
func (c *Core) schedule(r *record) {
	deadline := r.deadline
	r.timer = c.runtime.AfterFunc(deadline.Sub(c.runtime.Now()), func() {
		c.mu.Lock()
		defer c.mu.Unlock()
		if r.deadline != deadline || r.status == Expired {
			return
		}
		c.status(r)
		if r.status != Expired {
			c.schedule(r)
		}
	})
}

// status enforces the deadline even when scheduled cleanup is delayed.
func (c *Core) status(r *record) Status {
	if !r.deadline.IsZero() && !c.runtime.Now().Before(r.deadline) && r.status != Expired {
		r.status = Expired
		if r.timer != nil {
			r.timer.Stop()
			r.timer = nil
		}
	}
	return r.status
}

// Dispatch's transition to Dispatched is the dispatch-admission linearization
// point. It is serialized with Change/Detach, NOT atomic with native execution.
func (c *Core) Dispatch(ctx context.Context, t *Ticket) (Status, error) {
	c.mu.Lock()
	if c.draining {
		c.mu.Unlock()
		return 0, ErrDraining
	}
	if t == nil || !c.active(t.attachment) {
		c.mu.Unlock()
		return 0, ErrDenied
	}
	a := t.attachment
	r := a.records[t.id]
	if r == nil {
		c.mu.Unlock()
		return 0, ErrInvalid
	}
	if r.status != Admitted {
		s := c.status(r)
		c.mu.Unlock()
		return s, nil
	}
	if ctx.Err() != nil || !allowed(a, t.request) {
		c.terminal(r, NotDispatched)
		s := c.status(r)
		c.mu.Unlock()
		return s, ErrDenied
	}
	work, cancel := context.WithCancel(ctx)
	c.executions++
	c.updateIdle()
	r.status = Dispatched
	r.cancel = cancel
	// Cancellation fences publication without asserting the backend has stopped.
	stop := context.AfterFunc(work, func() {
		c.mu.Lock()
		defer c.mu.Unlock()
		if r.status == Dispatched {
			c.terminal(r, Unknown)
		}
	})
	startedAt := c.runtime.Now()
	c.mu.Unlock()
	result, err := observeResult(work, c.backend, t.request)
	c.mu.Lock()
	defer c.mu.Unlock()
	stop()
	defer func() {
		clear(result.Envelope)
		c.executions--
		c.updateIdle()
	}()
	if r.status != Dispatched {
		return c.status(r), nil
	}
	if !c.active(a) || work.Err() != nil || err != nil {
		c.terminal(r, Unknown)
		return c.status(r), nil
	}
	if err = c.payloads.Put(key(a, t.id), result.Envelope); err != nil {
		c.terminal(r, Unknown)
		return c.status(r), nil
	}
	if s := result.Screenshot; s != nil {
		// Eligibility is best effort; rejection cannot undo payload publication.
		m := clickCapture{id: s.captureID, session: s.sessionLabel, process: s.processID, window: s.windowID, width: s.width, height: s.height}
		_ = c.registerClickCaptureLocked(a, m, startedAt, startedAt.Add(maxClickCaptureAge))
	}
	c.terminal(r, Observed)
	return c.status(r), nil
}

// Change is ChangeBatch for exactly one affected attachment. Shared authority
// mutations must use ChangeBatch with ALL affected attachments.
func (c *Core) Change(a *Attachment, mutate func()) error {
	return c.ChangeBatch([]*Attachment{a}, mutate)
}

// ChangeBatch validates the entire nonempty list before invoking mutate once,
// then invalidates all listed attachments under the same lock as admission,
// dispatch and publication. Duplicate attachments are harmless. Composition must
// supply every affected attachment; the core cannot infer authority dependencies.
// mutate must be bounded, nonblocking, nonpanicking and must not reenter Core.
// This is not a persistence transaction, rollback mechanism or native atomicity.
func (c *Core) ChangeBatch(affected []*Attachment, mutate func()) error {
	c.mu.Lock()
	defer c.mu.Unlock()
	if len(affected) == 0 || mutate == nil {
		return ErrDenied
	}
	for _, a := range affected {
		if !c.active(a) {
			return ErrDenied
		}
	}
	mutate()
	for _, a := range affected {
		c.invalidate(a)
	}
	return nil
}
func (c *Core) invalidate(a *Attachment) {
	for key, capture := range c.clickCaptures {
		if capture != nil && capture.attachment == a {
			c.retireClickCaptureLocked(key, capture)
		}
	}
	if c.lease != nil && c.lease.attachment == a {
		c.lease = nil
		c.updateIdle()
	}
	for _, r := range a.records {
		if r.status == Admitted {
			c.terminal(r, NotDispatched)
		} else if r.status == Dispatched {
			c.terminal(r, Unknown)
		}
	}
	_ = c.payloads.Detach(a.client, a.id)
}
func (c *Core) Detach(a *Attachment) error {
	c.mu.Lock()
	defer c.mu.Unlock()
	if a == nil || !c.attachments[a] {
		return ErrDenied
	}
	if a.active {
		a.active = false
		c.activeAttachments--
	}
	defer c.updateIdle()
	c.invalidate(a)
	return nil
}
func (c *Core) Status(a *Attachment, id [32]byte) (Status, error) {
	c.mu.Lock()
	defer c.mu.Unlock()
	if !c.active(a) {
		return 0, ErrDenied
	}
	if r := a.records[id]; r != nil {
		return c.status(r), nil
	}
	return 0, ErrUnavailable
}
func (c *Core) Fetch(a *Attachment, id [32]byte) ([]byte, error) {
	c.mu.Lock()
	defer c.mu.Unlock()
	if !c.active(a) {
		return nil, ErrDenied
	}
	data, err := c.payloads.Get(key(a, id))
	if err != nil {
		return nil, ErrUnavailable
	}
	return data, nil
}
func (c *Core) ACK(a *Attachment, id [32]byte) error {
	c.mu.Lock()
	defer c.mu.Unlock()
	if !c.active(a) {
		return ErrDenied
	}
	if err := c.payloads.Acknowledge(key(a, id)); err != nil {
		return ErrUnavailable
	}
	return nil
}

// Cancel permanently consumes the ID. Unknown means dispatch was admitted,
// not that cancellation reached or stopped the backend.
func (c *Core) Cancel(a *Attachment, id [32]byte) error {
	c.mu.Lock()
	defer c.mu.Unlock()
	if !c.active(a) {
		return ErrDenied
	}
	r := a.records[id]
	if r == nil {
		return ErrUnavailable
	}
	if r.status == Admitted {
		c.terminal(r, NotDispatched)
	} else if r.status == Dispatched {
		c.terminal(r, Unknown)
	}
	return nil
}
