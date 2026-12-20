package broker

import (
	"fmt"
	"path/filepath"
	"runtime"
	"time"

	"github.com/google/uuid"
)

// DiagnosticLimit bounds each inventory and the retained transition history.
const DiagnosticLimit = 32

// TicketDiagnostic is metadata, not authority. OriginalOwner never follows a
// replacement epoch. Host-only work deliberately has no invented session owner.
type TicketDiagnostic struct {
	FirstFailure          FailureDiagnostic
	ID                    string
	OriginalOwner         Owner
	Created               time.Time
	Producer              string // compiled source callsite, never a runtime error or payload
	OperationID           string
	InitialKind           WorkKind
	CurrentKind           WorkKind
	Unresolved            bool
	Scope                 ScopeDiagnostic
	FirstUnresolvedReason FailureCause // bounded originating branch category, not a durable outcome
	FirstUnresolvedSource string       // first reporting source callsite
}

// ScopeDiagnostic is a constant-size summary, not a settlement record.
// JoinFailures is a subset of OutstandingJoins.
type ScopeDiagnostic struct {
	PendingHandoffs                                        int
	Sealed                                                 bool
	OutstandingJoins, JoinFailures                         int
	UnreportedWrites, RequiredWritesPending, UnknownWrites int
}

type ClosureDiagnostic struct {
	ID      string
	Owner   Owner
	Created time.Time
	Origin  string
	State   string
}

type DiagnosticEvent struct {
	At         time.Time
	Transition string
	Ticket     *TicketDiagnostic  `json:",omitempty"`
	Closure    *ClosureDiagnostic `json:",omitempty"`
}

func diagnosticCallsite(skip int) string {
	_, file, line, ok := runtime.Caller(skip + 1)
	if !ok {
		return "unknown"
	}
	return fmt.Sprintf("%s:%d", filepath.Base(filepath.Dir(file))+"/"+filepath.Base(file), line)
}
func (a *Admission) nextDiagnosticIDLocked() string {
	return a.host + "/" + uuid.NewString()
}

// SetDiagnosticObserver installs an uncertainty observer. It runs after the
// admission lock is released; consumers must not infer durable outcomes from it.
// Closure lifecycle history is retained in snapshots, without success-log noise.
func (a *Admission) SetDiagnosticObserver(observer func(DiagnosticEvent)) {
	a.mu.Lock()
	defer a.mu.Unlock()
	a.diagnosticObserver = observer
}

// SetDiagnosticOperation records the first known internal operation identifier.
// Callers must not supply request bodies, endpoints, credentials or error text.
func (t *WorkTicket) SetDiagnosticOperation(id string) {
	t.a.mu.Lock()
	defer t.a.mu.Unlock()
	if t.diagnostic.OperationID == "" {
		t.diagnostic.OperationID = id
	}
}
func (t *WorkTicket) diagnosticLocked() TicketDiagnostic {
	d := t.diagnostic
	d.CurrentKind, d.Unresolved = t.kind, t.uncertainLocked()
	if s := t.scope; s != nil {
		d.Scope = ScopeDiagnostic{
			Sealed: s.sealed, OutstandingJoins: len(s.joins), JoinFailures: s.failedJoins,
			UnreportedWrites:      len(s.writes) - s.pending - s.unknown,
			RequiredWritesPending: s.pending, UnknownWrites: s.unknown,
		}
		for j := range s.joins {
			if j.kind == JoinRequiredHandoff {
				d.Scope.PendingHandoffs++
			}
		}
	}
	return d
}
func (t *WorkTicket) Diagnostic() TicketDiagnostic {
	t.a.mu.Lock()
	defer t.a.mu.Unlock()
	return t.diagnosticLocked()
}
func (a *Admission) recordDiagnosticLocked(e DiagnosticEvent) *DiagnosticEvent {
	e.At = time.Now().UTC()
	a.diagnosticSequence++
	// Never retain pointers to mutable accounting or expose them to observers.
	if e.Ticket != nil {
		d := *e.Ticket
		e.Ticket = &d
	}
	if e.Closure != nil {
		d := *e.Closure
		e.Closure = &d
	}
	if len(a.diagnosticEvents) == DiagnosticLimit {
		copy(a.diagnosticEvents, a.diagnosticEvents[1:])
		a.diagnosticEvents = a.diagnosticEvents[:DiagnosticLimit-1]
	}
	a.diagnosticEvents = append(a.diagnosticEvents, e)
	out := e
	if e.Ticket != nil {
		d := *e.Ticket
		out.Ticket = &d
	}
	return &out
}
func (a *Admission) ticketEventLocked(t *WorkTicket, transition string) *DiagnosticEvent {
	d := t.diagnosticLocked()
	return a.recordDiagnosticLocked(DiagnosticEvent{Transition: transition, Ticket: &d})
}
func (a *Admission) closureLocked(s *admissionSession, origin string) *Closure {
	s.endViewersLocked()
	c := &Closure{a: a, s: s, diagnostic: ClosureDiagnostic{ID: a.nextDiagnosticIDLocked(), Owner: s.owner, Created: time.Now().UTC(), Origin: origin, State: "reserved"}}
	a.recordDiagnosticLocked(DiagnosticEvent{Transition: "reserved", Closure: &c.diagnostic})
	return c
}

func appendDiagnosticBounded(out []TicketDiagnostic, t *WorkTicket) []TicketDiagnostic {
	d := t.diagnosticLocked()
	// Stable oldest-first selection without allocating for the full inventory.
	i := 0
	for i < len(out) && (out[i].Created.Before(d.Created) || (out[i].Created.Equal(d.Created) && out[i].ID < d.ID)) {
		i++
	}
	if i >= DiagnosticLimit {
		return out
	}
	if len(out) < DiagnosticLimit {
		out = append(out, d)
	}
	copy(out[i+1:], out[i:len(out)-1])
	out[i] = d
	return out
}
