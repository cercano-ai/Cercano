package ui

import (
	tea "charm.land/bubbletea/v2"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
)

// historyAccess tracks a history read that began before this client controlled the
// chat. The host leaves tool data out of such a read, so the owner loads it again.
type historyAccess struct {
	attached     uint64 // subscription generation the host acknowledged
	reloaded     uint64 // subscription generation already reloaded; at most once each
	messagesOnly bool   // the current transcript was read without control
	lost         bool   // the host ended this client's control of the chat
}

// loseControl drops the recap and the suggestion, which come from private history,
// when the host says that another client controls the chat.
func (m *Model) loseControl(err error) {
	if status.Code(err) != codes.PermissionDenied {
		return
	}
	m.history.lost = true
	m.recap = ""
	m.setSuggestion("")
	m.relayout()
}

func (m *Model) setSuggestion(text string) {
	m.nextPromptSuggestion = text
	m.input.Suggestion = text
}

// reloadOwnedHistory reads the chat again once both facts are known: this client is
// attached, and the transcript came without tool data. Either can arrive first.
func (m Model) reloadOwnedHistory() (Model, tea.Cmd, bool) {
	g := m.taskSubscriptionGeneration
	if !m.history.messagesOnly || g == 0 || m.history.attached != g || m.history.reloaded == g ||
		m.taskSubscriptionParent != m.convID || m.streaming {
		return m, nil, false
	}
	m.history.reloaded = g
	next, cmd := m.beginAttachedResume(m.convID)
	return next, cmd, true
}
