package ui

import (
	"context"
	"fmt"
	"time"

	"cercano/source/clients/cli/internal/form"
	"cercano/source/server/pkg/agentclient"
	"cercano/source/server/pkg/proto"
	tea "charm.land/bubbletea/v2"
)

type openGoogleAccountMsg struct{}
type googleAccountResultMsg struct {
	attempt uint64
	status  *proto.GoogleAccountStatus
	err     error
	stream  <-chan agentclient.GoogleAccountMsg
}
type googleAccountModal struct {
	attempt uint64
	status  *proto.GoogleAccountStatus
	text    string
	cancel  context.CancelFunc
	busy    bool
}

func googleAccountSection() form.Section {
	return form.Section{Title: "Google Workspace", Fields: []form.Field{
		form.NewReadOnly("google-tools", "Workspace tools", "see Google account", "Google consent does not authorize tool actions"),
		form.NewButton("google-account", "Google account: status / connect / reconnect / disconnect", true),
	}}
}
func waitGoogleAccount(attempt uint64, ch <-chan agentclient.GoogleAccountMsg) tea.Cmd {
	return func() tea.Msg {
		v, ok := <-ch
		if !ok {
			return googleAccountResultMsg{attempt: attempt}
		}
		return googleAccountResultMsg{attempt: attempt, status: v.Status, err: v.Err, stream: ch}
	}
}
func googleAccountRequest(c *agentclient.Client, ctx context.Context, attempt uint64, action string) tea.Cmd {
	return func() tea.Msg {
		r := googleAccountResultMsg{attempt: attempt}
		if c == nil {
			r.err = fmt.Errorf("agent unavailable")
			return r
		}
		switch action {
		case "connect":
			ch, err := c.ConnectGoogle(ctx)
			if err != nil {
				r.err = err
				return r
			}
			return waitGoogleAccount(attempt, ch)()
		case "disconnect":
			r.status, r.err = c.DisconnectGoogle(ctx)
		default:
			r.status, r.err = c.GoogleStatus(ctx)
		}
		return r
	}
}
func (m Model) startGoogleAccount(action string) (tea.Model, tea.Cmd) {
	if m.googleAccountModal == nil {
		m.googleAccountModal = &googleAccountModal{}
	}
	g := m.googleAccountModal
	if g.cancel != nil {
		g.cancel()
	}
	m.googleAccountAttempt++
	g.attempt = m.googleAccountAttempt
	g.busy = true
	g.status = nil // A new attempt must not present the previous attempt as current.
	g.text = "Loading Google account…"
	// Cancellation is owned by the modal before the asynchronous RPC starts.
	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Minute)
	g.cancel = cancel
	return m, googleAccountRequest(m.agent, ctx, g.attempt, action)
}
func (m Model) googleAccountKey(key string) (tea.Model, tea.Cmd) {
	g := m.googleAccountModal
	if key == "esc" || key == "ctrl+c" {
		if g.cancel != nil {
			g.cancel()
		}
		m.googleAccountModal = nil
		return m, nil
	}
	if g.busy {
		return m, nil
	}
	switch key {
	case "c", "r":
		return m.startGoogleAccount("connect")
	case "d":
		return m.startGoogleAccount("disconnect")
	case "s":
		return m.startGoogleAccount("status")
	}
	return m, nil
}
func (m Model) googleAccountResult(msg googleAccountResultMsg) (tea.Model, tea.Cmd) {
	g := m.googleAccountModal
	if g == nil || g.attempt != msg.attempt {
		return m, nil
	}
	if msg.err != nil {
		g.status = nil
		g.busy = false
		g.text = "Google account request unavailable"
		if msg.err == agentclient.ErrGoogleTopology {
			g.text = msg.err.Error()
		}
		if g.cancel != nil {
			g.cancel()
		}
		return m, nil
	}
	if msg.status == nil {
		g.status = nil
		g.busy = false
		g.text = "Google sign-in stream closed; press s to refresh status"
		if g.cancel != nil {
			g.cancel()
		}
		return m, nil
	}
	g.status = msg.status
	g.text = msg.status.State + "\n" + msg.status.Action
	if msg.status.Email != "" {
		g.text += "\nAccount: " + msg.status.Email
	}
	if msg.status.Done {
		g.busy = false
		if g.cancel != nil {
			g.cancel()
		}
		return m, nil
	}
	return m, waitGoogleAccount(msg.attempt, msg.stream)
}

// Only explicit, known upstream states may describe tool readiness. Account
// connection and OAuth consent are not evidence of readiness or permission.
func googleUpstreamLabel(status *proto.GoogleAccountStatus) string {
	if status != nil {
		switch status.UpstreamState {
		case "ready":
			return "READY"
		case "setup-required":
			return "SETUP-REQUIRED"
		case "unavailable":
			return "UNAVAILABLE"
		case "disabled": // Older servers explicitly reported disabled.
			return "DISABLED"
		}
	}
	return "UNAVAILABLE"
}

func (g *googleAccountModal) view() string {
	return "Google account\n\n" + g.text + "\n\nWorkspace tools: " + googleUpstreamLabel(g.status) + ".\nGoogle consent and tool-action permission are separate.\nTool readiness does not grant permission to act.\n\n[c] connect  [r] reconnect  [d] disconnect  [s] status  [esc] cancel/close"
}
