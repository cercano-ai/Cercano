package broker

import "time"

// LifecycleBlockers is a trusted composition snapshot, never wire input.
// HelpersQuiescent explicitly confirms all external helpers have stopped work;
// false includes unknown state, even after Backend.Observe has returned.
// Leases and OtherActivity are nonnegative counts of external activity.
// Composition must serialize snapshot producers and register activity BEFORE
// starting it, and remove it only after completion. Stale or false assertions
// provide no shutdown guarantee. This API confers no target authorization.
type LifecycleBlockers struct {
	HelpersQuiescent bool
	Leases           int
	OtherActivity    int
}

// SetLifecycleBlockers replaces the complete external trusted snapshot under the
// core lock, never internal lease ownership or actual execution accounting.
// Once draining, all updates are rejected; callers must not start work when
// registration fails. There is no UI lifetime ownership requirement.
func (c *Core) SetLifecycleBlockers(b LifecycleBlockers) error {
	c.mu.Lock()
	defer c.mu.Unlock()
	if c.draining {
		return ErrDraining
	}
	if b.Leases < 0 || b.OtherActivity < 0 {
		return ErrInvalid
	}
	c.blockers = b
	c.updateIdle()
	return nil
}

// updateIdle is called under mu only at activity transitions, never on reads.
func (c *Core) updateIdle() {
	eligible := c.activeAttachments == 0 && c.executions == 0 && c.lease == nil &&
		c.blockers.HelpersQuiescent && c.blockers.Leases == 0 && c.blockers.OtherActivity == 0
	if eligible && !c.idleEligible {
		c.idleSince = c.runtime.Now()
	} else if !eligible {
		c.idleSince = time.Time{}
	}
	c.idleEligible = eligible
}

// TryBeginIdleDrain irreversibly fences Attach, Admit, Dispatch and external
// activity registration under their shared lock after continuous eligibility.
// idleFor must be positive; there is no production timeout default or timer.
// True also means an earlier call already latched draining. No records or
// payloads are deleted and no native teardown, kill, retry or Store.Close occurs.
func (c *Core) TryBeginIdleDrain(idleFor time.Duration) (bool, error) {
	c.mu.Lock()
	defer c.mu.Unlock()
	if idleFor <= 0 {
		return false, ErrInvalid
	}
	if c.draining {
		return true, nil
	}
	if !c.idleEligible || c.runtime.Now().Sub(c.idleSince) < idleFor {
		return false, nil
	}
	c.draining = true
	return true, nil
}
