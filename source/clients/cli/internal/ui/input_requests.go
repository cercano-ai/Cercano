package ui

import (
	"math"
	"strings"
	"time"
	"unicode"

	"cercano/source/clients/cli/internal/theme"
	"cercano/source/server/pkg/agentclient"
	"cercano/source/server/pkg/proto"
	"charm.land/lipgloss/v2"
	"github.com/charmbracelet/x/ansi"
)

func inputRequestText(text string) string {
	return strings.TrimSpace(strings.Map(func(r rune) rune {
		if unicode.IsControl(r) && r != '\n' && r != '\t' {
			return -1
		}
		return r
	}, ansi.Strip(text)))
}

func (m *Model) applyInputRequests(state *proto.InputRequestState) {
	if m.convID == "" || state.GetConversationId() != m.convID {
		return
	}
	if state.GetSnapshot() {
		m.openInputRequests = make(map[string]bool, len(state.GetOpened()))
		m.inputRequestSnapshot = true
	} else if !m.inputRequestSnapshot {
		return
	}
	main := m.mainChat()
	added := false
	for _, request := range state.GetOpened() {
		id := request.GetId()
		if id == "" || m.openInputRequests[id] {
			continue
		}
		m.openInputRequests[id] = true
		present := m.composeToolUseID != "" && m.composeInputID == id
		for _, c := range append([]*confirmRequest{m.pendingConfirm}, m.confirmQueue...) {
			if c != nil && c.inputID == id {
				present = true
				c.stale = false
			}
		}
		// A local hotkey is not a server acknowledgement. Restore the control
		// if a fresh snapshot still lists it after an interrupted decision RPC.
		if state.Snapshot && !present {
			delete(m.deliveredInputs, id)
		}
		m.presentInput(request)
		// An attachment reconnect can repeat an open request in its snapshot.
		// Deduplicate the notice by identity, never by matching transcript prose.
		found := false
		for _, entry := range main.Entries() {
			if entry != nil && entry.inputRequestID == id {
				found = true
				break
			}
		}
		if found {
			continue
		}
		heading := "Input requested"
		if source := inputRequestText(request.GetSource()); source != "" {
			heading += " from " + source
		}
		if question := inputRequestText(request.GetQuestion()); question != "" {
			heading += ": " + question
		}
		main.AppendNotice(&Entry{Role: RoleSystem, Content: heading, inputRequestID: id})
		added = true
	}
	delete(m.openInputRequests, state.GetClosedId())
	if id := state.GetClosedId(); id != "" {
		if m.deliveredInputs == nil {
			m.deliveredInputs = map[string]bool{}
		}
		m.deliveredInputs[id] = true // Suppress a slower copy from the turn stream.
	}
	m.pruneInputConfirms(func(id string) bool {
		return id == state.GetClosedId() || state.GetSnapshot() && !m.openInputRequests[id]
	})
	if added && m.activeChat() == main {
		m.refreshViewport()
	}
}

func (m *Model) openInputRequestNotices() []*Entry {
	var notices []*Entry
	for _, entry := range m.mainChat().Entries() {
		if entry != nil && m.openInputRequests[entry.inputRequestID] {
			notices = append(notices, entry)
		}
	}
	return notices
}

func (m *Model) clearInputRequestNotices() {
	main := m.mainChat()
	entries := main.Entries()
	for _, entry := range entries {
		if entry == nil || entry.inputRequestID == "" {
			continue
		}
		kept := make([]*Entry, 0, len(entries)-1)
		for _, entry := range entries {
			if entry == nil || entry.inputRequestID == "" {
				kept = append(kept, entry)
			}
		}
		main.SetEntries(kept)
		return
	}
}

func (m Model) pulseMainTab() bool {
	return len(m.openInputRequests) != 0 && m.hasSubAgentTabs() &&
		m.chatTabs.active != mainChatTabID && !m.contentPageActive() &&
		(m.devHost == nil || !m.devHost.detached)
}

func (m Model) inputRequestTabStyle() *lipgloss.Style {
	const period = 2400 * time.Millisecond
	var phase float64
	if !m.inputRequestPulseTime.IsZero() {
		phase = float64(m.inputRequestPulseTime.UnixNano()%int64(period)) / float64(period)
	}
	strength := .12 + .24*(1-math.Cos(2*math.Pi*phase))/2
	bg := theme.Lerp(m.palette.BgDeep, m.palette.Accent, strength)
	fg := theme.ContrastText(bg, m.palette.Bright, m.palette.BgDeep)
	style := lipgloss.NewStyle().Foreground(fg).Background(bg)
	return &style
}

// Both the turn stream and the live attachment can deliver the same waiter.
func (m *Model) enqueueInputConfirm(id string, c *confirmRequest) {
	if id != "" {
		if m.deliveredInputs[id] {
			return
		}
		if m.deliveredInputs == nil {
			m.deliveredInputs = map[string]bool{}
		}
		m.deliveredInputs[id] = true
		c.inputID = id
	}
	m.enqueueConfirmation(c)
}
func (m *Model) presentInput(r *proto.InputRequest) {
	switch r.Kind {
	case "permission":
		p := r.Permission
		if p.GetToolUseId() == "" || r.DecisionConversationId == "" || p.InputRequestId != r.Id {
			return
		}
		m.enqueueInputConfirm(r.Id, toolConfirm(&pendingToolCall{decisionConversation: r.DecisionConversationId, Background: p.BackgroundTurn || r.DecisionConversationId != m.convID, ToolUseID: p.ToolUseId, Name: p.ToolName, Args: p.ArgsJson, Permission: p.Tier, Disclosure: p.Disclosure, Destructive: p.Destructive}))
	case "authentication":
		a := r.Authentication
		if a.GetProfileName() == "" || a.ConversationId == "" || a.RequestId == "" {
			return
		}
		m.enqueueInputConfirm(r.Id, authenticationConfirm(agentclient.AuthenticationRequired{ConversationID: a.ConversationId, RequestID: a.RequestId, Provider: a.Provider, Profile: a.ProfileName, Reason: a.Reason, Fallback: a.Fallback, RetrySafe: a.RetrySafe}))
	}
}
func (m *Model) pruneInputConfirms(closed func(string) bool) {
	dead := func(c *confirmRequest) bool { return c != nil && c.inputID != "" && closed(c.inputID) }
	if dead(m.pendingConfirm) {
		m.pendingConfirm = nil
	}
	q := m.confirmQueue[:0]
	for _, c := range m.confirmQueue {
		if !dead(c) {
			q = append(q, c)
		}
	}
	m.confirmQueue = q
	if m.authLogin != nil && dead(m.authLogin.gate) {
		m.removeAuthentication(m.authLogin.gate.auth.ConversationID, m.authLogin.gate.auth.RequestID)
	}
	if m.composeInputID != "" && closed(m.composeInputID) {
		m.composeToolUseID = ""
		m.composeInputID = ""
		m.composeConversation = ""
	}
	m.advanceConfirmation()
}
func (m *Model) resetInputAttachment() {
	m.openInputRequests = nil
	m.inputRequestSnapshot = false
	m.pruneInputConfirms(func(string) bool { return true })
	m.deliveredInputs = nil
}
