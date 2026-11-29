package ui

import (
	"fmt"
	"strings"
	"testing"

	"cercano/source/server/pkg/proto"
)

func TestGoogleAccountReadyStatus(t *testing.T) {
	m := Model{googleAccountModal: &googleAccountModal{attempt: 1}}
	next, _ := m.googleAccountResult(googleAccountResultMsg{attempt: 1, status: &proto.GoogleAccountStatus{State: "connected", CredentialConnected: true, UpstreamState: "ready", Done: true}})
	m = next.(Model)
	if v := m.googleAccountModal.view(); !strings.Contains(v, "Workspace tools: READY") {
		t.Fatalf("ready upstream is misrepresented: %s", v)
	}
}

func TestGoogleAccountUpstreamWhitelist(t *testing.T) {
	for _, tc := range []struct{ state, want string }{
		{"ready", "READY"}, {"setup-required", "SETUP-REQUIRED"}, {"unavailable", "UNAVAILABLE"},
		{"disabled", "DISABLED"}, {"", "UNAVAILABLE"}, {"enabled", "UNAVAILABLE"},
		{"READY", "UNAVAILABLE"}, {"ready\nsecret", "UNAVAILABLE"},
	} {
		t.Run(tc.state, func(t *testing.T) {
			m := Model{googleAccountModal: &googleAccountModal{attempt: 1}}
			next, _ := m.googleAccountResult(googleAccountResultMsg{attempt: 1, status: &proto.GoogleAccountStatus{State: "connected", CredentialConnected: true, UpstreamState: tc.state, Done: true}})
			v := next.(Model).googleAccountModal.view()
			if !strings.Contains(v, "Workspace tools: "+tc.want+".") || !strings.Contains(v, "permission are separate") || !strings.Contains(v, "does not grant permission") || strings.Contains(v, "secret") {
				t.Fatal(v)
			}
		})
	}
	if got := googleUpstreamLabel(nil); got != "UNAVAILABLE" {
		t.Fatal(got)
	}
}

func TestGoogleAccountUpstreamAttemptIsolation(t *testing.T) {
	m := Model{}
	next, _ := m.startGoogleAccount("status")
	m = next.(Model)
	old := m.googleAccountAttempt
	next, _ = m.startGoogleAccount("status")
	m = next.(Model)
	defer m.googleAccountModal.cancel()
	ready := &proto.GoogleAccountStatus{UpstreamState: "ready", Done: true}
	next, cmd := m.googleAccountResult(googleAccountResultMsg{attempt: old, status: ready})
	m = next.(Model)
	if cmd != nil || m.googleAccountModal.status != nil || strings.Contains(m.googleAccountModal.view(), "tools: READY") {
		t.Fatal("stale ready result accepted")
	}
	next, _ = m.googleAccountResult(googleAccountResultMsg{attempt: m.googleAccountAttempt, status: ready})
	m = next.(Model)
	next, _ = m.googleAccountKey("esc")
	m = next.(Model)
	next, cmd = m.googleAccountResult(googleAccountResultMsg{attempt: m.googleAccountAttempt, status: ready})
	if next.(Model).googleAccountModal != nil || cmd != nil {
		t.Fatal("closed modal accepted ready result")
	}
}

func TestGoogleAccountUpstreamErrorDoesNotReflectOrRetainReady(t *testing.T) {
	for _, streamClosed := range []bool{false, true} {
		m := Model{googleAccountModal: &googleAccountModal{attempt: 1, status: &proto.GoogleAccountStatus{UpstreamState: "ready"}}}
		msg := googleAccountResultMsg{attempt: 1}
		if !streamClosed {
			msg.err = fmt.Errorf("private-secret")
		}
		next, _ := m.googleAccountResult(msg)
		v := next.(Model).googleAccountModal.view()
		if !strings.Contains(v, "tools: UNAVAILABLE") || strings.Contains(v, "private-secret") {
			t.Fatal(v)
		}
	}
}
