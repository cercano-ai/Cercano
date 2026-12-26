package taskrun

import "cercano/source/server/internal/broker"

// CancelConversation fences new independent launches and cancels all in-memory
// executions in this conversation's descendant tree. Finished task records are
// not mistaken for running work. The host must still wait for admission tickets
// (including terminal persistence) before relinquishing ownership.
func (m *Manager) CancelConversation(parent, epoch string) {
	m.mu.Lock()
	defer m.mu.Unlock()
	if m.cutoverParents == nil {
		m.cutoverParents = make(map[string]bool)
	}
	if m.cutoverEpoch == nil {
		m.cutoverEpoch = make(map[string]string)
	}
	m.cutoverEpoch[parent] = epoch
	m.cutoverParents[parent] = true
	// Keep ancestry for the manager lifetime: a finished task can have a live
	// independent descendant. All launch publication uses this same mutex.
	selected := map[string]bool{parent: true}
	for changed := true; changed; {
		changed = false
		for child, p := range m.childParents {
			if selected[p] && !selected[child] {
				selected[child] = true
				m.cutoverParents[child] = true
				changed = true
			}
		}
	}
	for _, e := range m.active {
		if selected[e.parent] && m.cutoverLocked(e.parent, e.owner) {
			e.stop = true
			e.cancel()
		}
	}
}

// ReleaseParked cancels only the executors parked on committed safe pauses in
// the conversation's descendant tree, for an epoch-bound terminal release. A
// pause is durable before its executor parks, so cancellation preserves the
// continuation: the pause wait unwinds with the executor context and a later
// parent review turn re-offers the pending request. Executors that are still
// running, stopping, or fenced are untouched — the terminal drain waits for
// their results and safe writes by design. Returns how many parked executors
// were cancelled.
func (m *Manager) ReleaseParked(parent, epoch string) int {
	m.mu.Lock()
	defer m.mu.Unlock()
	selected := map[string]bool{parent: true}
	for changed := true; changed; {
		changed = false
		for child, p := range m.childParents {
			if selected[p] && !selected[child] {
				selected[child] = true
				changed = true
			}
		}
	}
	released := 0
	for _, e := range m.active {
		if !selected[e.parent] || e.extension == nil || e.stop || e.budgetFenced {
			continue
		}
		if epoch != "" && e.owner.Epoch != epoch {
			continue
		}
		e.cancel()
		released++
	}
	return released
}

func (m *Manager) cutoverLocked(parent string, owner broker.Owner) bool {
	return m.cutoverParents[parent] && (m.cutoverEpoch[parent] == "" || m.cutoverEpoch[parent] == owner.Epoch)
}

// HasActiveTree is a read-only hint. Follow retained ancestry even if the
// task that launched an independent descendant has already finished.
func (m *Manager) HasActiveTree(owner broker.Owner) bool {
	m.mu.Lock()
	defer m.mu.Unlock()
	for _, e := range m.active {
		if e.parent == owner.Conversation {
			if e.owner == owner {
				return true
			}
			continue
		}
		for p, n := e.parent, len(m.childParents); p != "" && n > 0; n-- {
			p = m.childParents[p]
			if p == owner.Conversation {
				return true
			}
		}
	}
	return false
}
