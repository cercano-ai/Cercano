package builtins

import (
	"context"
	"encoding/json"
	"strings"
	"testing"

	"cercano/source/server/internal/capabilities"
)

func TestRestartAgent_Meta(t *testing.T) {
	c := RestartAgent()
	if c.Name() != "restart_agent" {
		t.Errorf("Name() = %q", c.Name())
	}
	// X-tier is load-bearing: the bounce severs every in-flight turn and every
	// attached CLI connection, so it must always confirm at the y/n/d/c gate.
	if c.Tier() != capabilities.TierX {
		t.Errorf("Tier() = %q, want TierX", c.Tier())
	}
	if !c.Surfaces().Has(capabilities.SurfaceAgent) {
		t.Error("missing SurfaceAgent")
	}
	// Restarting the host process from an external MCP client is not meaningful.
	if c.Surfaces().Has(capabilities.SurfaceMCP) {
		t.Error("restart_agent must NOT be exposed over MCP")
	}
}

func TestRestartAgent_Execute_InvokesHookWithReason(t *testing.T) {
	var gotReason string
	var called bool
	svc := capabilities.Services{RestartAgent: func(reason string) error {
		called = true
		gotReason = reason
		return nil
	}}
	args, _ := json.Marshal(map[string]any{"reason": "binary rebuilt"})
	call := &capabilities.Call{Args: args, Svc: svc}

	res, err := RestartAgent().Execute(context.Background(), call)
	if err != nil {
		t.Fatalf("Execute: %v", err)
	}
	if !called {
		t.Fatal("RestartAgent hook was not invoked")
	}
	if gotReason != "binary rebuilt" {
		t.Fatalf("hook reason = %q, want %q", gotReason, "binary rebuilt")
	}
	if res == nil || res.Text == "" {
		t.Fatal("expected a non-empty result")
	}
}

func TestRestartAgent_Execute_NoArgsUsesDefaultReason(t *testing.T) {
	var gotReason string
	svc := capabilities.Services{RestartAgent: func(reason string) error {
		gotReason = reason
		return nil
	}}
	call := &capabilities.Call{Args: nil, Svc: svc}

	if _, err := RestartAgent().Execute(context.Background(), call); err != nil {
		t.Fatalf("Execute with no args: %v", err)
	}
	if gotReason == "" {
		t.Fatal("expected a non-empty default reason")
	}
}

func TestRestartAgent_Execute_NilHookErrors(t *testing.T) {
	call := &capabilities.Call{Args: json.RawMessage(`{}`), Svc: capabilities.Services{}}
	if _, err := RestartAgent().Execute(context.Background(), call); err == nil {
		t.Fatal("expected an error when RestartAgent hook is nil")
	}
}

func TestRestartAgent_Execute_DefaultFollowUpForOrdinaryInstalls(t *testing.T) {
	svc := capabilities.Services{RestartAgent: func(string) error { return nil }}
	call := &capabilities.Call{Args: json.RawMessage(`{}`), Svc: svc}

	res, err := RestartAgent().Execute(context.Background(), call)
	if err != nil {
		t.Fatalf("Execute: %v", err)
	}
	// Ordinary installs: the CLI reconnect loop relaunches the fresh agent, so
	// the result must promise an automatic relaunch (no user action needed).
	if !strings.Contains(res.Text, "CLI reconnect loop") {
		t.Errorf("ordinary-install result = %q, want the CLI reconnect loop follow-up", res.Text)
	}
}

func TestRestartAgent_Execute_NoticeOverridesDefaultFollowUp(t *testing.T) {
	const notice = "the development host will exit and nothing relaunches it automatically — restart the CLI so the launcher starts a fresh host"
	svc := capabilities.Services{
		RestartAgent:       func(string) error { return nil },
		RestartAgentNotice: notice,
	}
	call := &capabilities.Call{Args: json.RawMessage(`{}`), Svc: svc}

	res, err := RestartAgent().Execute(context.Background(), call)
	if err != nil {
		t.Fatalf("Execute: %v", err)
	}
	// Pinned dev-host sessions: promising an automatic reconnect would be a
	// lie — nothing relaunches the host. The mode notice must win, and the
	// ordinary-install promise must not appear.
	if !strings.Contains(res.Text, notice) {
		t.Errorf("dev-host result = %q, want the startup-mode notice", res.Text)
	}
	if strings.Contains(res.Text, restartAgentDefaultFollowUp) {
		t.Errorf("dev-host result = %q, must not carry the ordinary-install follow-up", res.Text)
	}
}
