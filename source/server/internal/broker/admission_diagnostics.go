package broker

// AdmissionSnapshot is a copy of local accounting, not durable ownership proof.
// HostWork is host-wide and cannot be attributed to the requested owner.
// Diagnostic ticket identities are copies; no capabilities, terminals or receipts are exposed.
type AdmissionSnapshot struct {
	DiagnosticDelivery   DiagnosticDeliverySnapshot
	HostRetainedSessions int
	Retired              bool
	Retained             bool
	Open                 bool
	Closed               bool
	Draining             bool
	Attachments          int
	Work                 map[WorkKind]int
	UnresolvedWork       int
	HostWork             map[WorkKind]int
	UnresolvedHostWork   int
	Tickets              []TicketDiagnostic
	HostTickets          []TicketDiagnostic
	TicketsOmitted       int
	HostTicketsOmitted   int
	Closure              *ClosureDiagnostic
	RecentTransitions    []DiagnosticEvent // owner + host-only subset of the global ring
	TransitionsEvicted   uint64            // global host ring evictions, NOT an owner-filtered loss count
}

// Snapshot only reads accounting under its leaf lock. A mismatched owner never
// exposes another epoch's session. Host-wide counters are intentionally separate.
func (a *Admission) Snapshot(o Owner) AdmissionSnapshot {
	a.mu.Lock()
	defer a.mu.Unlock()
	out := AdmissionSnapshot{HostRetainedSessions: len(a.sessions), Retired: a.retired, Work: make(map[WorkKind]int), HostWork: make(map[WorkKind]int)}
	if a.diagnosticDelivery != nil {
		out.DiagnosticDelivery = DiagnosticDeliverySnapshot{Available: true, WriterLostEvents: a.diagnosticDelivery.LostEvents(), PendingDiagnostics: a.diagnosticDelivery.PendingDiagnostics()}
	}
	for t := range a.hostWork {
		out.HostWork[t.kind]++
		out.HostTickets = appendDiagnosticBounded(out.HostTickets, t)
		if t.uncertainLocked() {
			out.UnresolvedHostWork++
		}
	}
	if s := a.sessionLocked(o); s != nil {
		if s.closure != nil {
			d := s.closure.diagnostic
			out.Closure = &d
		}
		out.TicketsOmitted = max(0, len(s.work)-DiagnosticLimit)
		out.Retained = true
		out.Open = !a.retired && !s.closed
		out.Closed = s.closed
		out.Draining = s.draining
		out.Attachments = len(s.attachments)
		for t := range s.work {
			out.Work[t.kind]++
			out.Tickets = appendDiagnosticBounded(out.Tickets, t)
			if t.uncertainLocked() {
				out.UnresolvedWork++
			}
		}
	}
	out.HostTicketsOmitted = max(0, len(a.hostWork)-DiagnosticLimit)
	if a.diagnosticSequence > DiagnosticLimit {
		out.TransitionsEvicted = a.diagnosticSequence - DiagnosticLimit
	}
	for _, e := range a.diagnosticEvents {
		if e.Ticket != nil {
			if e.Ticket.OriginalOwner != o && e.Ticket.OriginalOwner != (Owner{Host: a.host}) {
				continue
			}
			d := *e.Ticket
			e.Ticket = &d
		}
		if e.Closure != nil {
			if e.Closure.Owner != o {
				continue
			}
			d := *e.Closure
			e.Closure = &d
		}
		out.RecentTransitions = append(out.RecentTransitions, e)
	}
	return out
}

// DiagnosticDeliveryReader must provide nonblocking atomic reads only. The writer
// retains ownership; these host-wide counts are not owner-filtered, nor delivery
// acknowledgements. WriterLostEvents includes non-diagnostic failure-log losses.
type DiagnosticDeliveryReader interface {
	LostEvents() uint64
	PendingDiagnostics() int64
}
type DiagnosticDeliverySnapshot struct {
	Available          bool
	WriterLostEvents   uint64
	PendingDiagnostics int64
}

func (a *Admission) SetDiagnosticDeliveryReader(reader DiagnosticDeliveryReader) {
	a.mu.Lock()
	defer a.mu.Unlock()
	a.diagnosticDelivery = reader
}
