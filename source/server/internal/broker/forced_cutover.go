package broker

// ForceCloseOwner fences an exact ownership epoch and revokes all terminal
// references, including idle/stale streams. It does not pretend that execution
// or persistence has completed: the caller cancels producers and waits for
// their existing tickets before committing an ownership transfer.
func (a *Admission) ForceCloseOwner(o Owner) (*Closure, error) {
	a.mu.Lock()
	defer a.mu.Unlock()
	s := a.sessionLocked(o)
	if s == nil {
		return nil, ErrAdmissionStale
	}
	if a.retired || s.closed {
		return nil, ErrAdmissionClosed
	}
	s.closed = true
	close(s.cutover)
	for t := range s.attachments {
		if t.terminal != "" {
			s.revoked[t.terminal] = true
		}
		close(t.revoked)
		delete(s.attachments, t)
	}
	s.terminals = make(map[string]int)
	s.activeTerminal = ""
	c := a.closureLocked(s, "forced_cutover")
	s.closure = c
	return c, nil
}

// ClosureStatus describes only the tickets on this closure, not host-wide
// work or ownership. The fields overlap: an uncertain ticket may also have a
// blocked join. Neither a refusal nor an empty snapshot authorizes a stop.
type ClosureStatus struct {
	Tickets              int
	UncertainTickets     int // legacy unresolved or at least one scoped unknown write
	UnknownWrites        int // scoped attempts, not tickets or legacy latch reports
	FailedJoins          int
	FencedRequiredWrites int // proven non-commit, but Retry is fenced
}

func (c *Closure) Status() (ClosureStatus, error) {
	c.a.mu.Lock()
	defer c.a.mu.Unlock()
	var status ClosureStatus
	if c.done || c.a.sessionLocked(c.s.owner) != c.s || c.s.closure != c {
		return status, ErrAdmissionStale
	}
	status.Tickets = len(c.s.work)
	for t := range c.s.work {
		if t.uncertainLocked() {
			status.UncertainTickets++
		}
		if s := t.scope; s != nil {
			status.UnknownWrites += s.unknown
			status.FailedJoins += s.failedJoins
			if s.retryFencedLocked() {
				status.FencedRequiredWrites += s.pending
			}
		}
	}
	return status, nil
}

// Pending preserves the ticket (not attempt) counts used by legacy callers.
func (c *Closure) Pending() (work, unresolved int, err error) {
	status, err := c.Status()
	return status.Tickets, status.UncertainTickets, err
}

// CutoverSignal is epoch-bound and does not infer activity from retention.
func (a *Admission) CutoverSignal(o Owner) (<-chan struct{}, error) {
	a.mu.Lock()
	defer a.mu.Unlock()
	s := a.sessionLocked(o)
	if s == nil {
		return nil, ErrAdmissionStale
	}
	return s.cutover, nil
}
