package googleworkspace

import (
	"context"
	"errors"
	"testing"

	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/secrets"
	"cercano/source/server/pkg/config"
)

func TestPrivateApplicationPrerequisites(t *testing.T) {
	for _, runtime := range []*PrivateToolRuntime{nil, {}, {Root: "/not/a/runtime", Executable: "/not/a/packaged/executable", Registry: agenttools.NewRegistry(), ToolScopes: map[string][]string{"audited": {"openid"}}}} {
		l := NewLifecycle(context.Background(), config.GoogleWorkspaceConfig{}, secrets.Options{}, LifecycleDependencies{PrivateTools: runtime})
		if err := l.StartPrivateTools(context.Background()); !errors.Is(err, ErrSetupRequired) {
			t.Fatalf("missing prerequisites: %v", err)
		}
		if l.PrivateToolsState() == "ready" {
			t.Fatal("false readiness")
		}
		l.Close()
		if err := l.StartPrivateTools(context.Background()); !errors.Is(err, ErrStopped) {
			t.Fatal("admitted after shutdown")
		}
	}
}

func TestPrivateApplicationBootstrapFrozen(t *testing.T) {
	r := &PrivateToolRuntime{Args: []string{"static"}, ToolScopes: map[string][]string{"audited": {"openid"}}}
	l := NewLifecycle(context.Background(), config.GoogleWorkspaceConfig{}, secrets.Options{}, LifecycleDependencies{PrivateTools: r})
	defer l.Close()
	r.Args[0] = "changed"
	r.ToolScopes["audited"][0] = "changed"
	delete(r.ToolScopes, "audited")
	if l.runtime.Args[0] != "static" || l.runtime.ToolScopes["audited"][0] != "openid" {
		t.Fatal("bootstrap mutable")
	}
}

func TestPrivateApplicationFenceRefusesLateReadiness(t *testing.T) {
	l := NewLifecycle(context.Background(), config.GoogleWorkspaceConfig{}, secrets.Options{}, LifecycleDependencies{PrivateTools: &PrivateToolRuntime{}})
	ctx, cancel := context.WithCancel(l.ctx)
	g := &privateToolGeneration{ctx: ctx, cancel: cancel, done: make(chan struct{}), ready: true}
	l.tools = g
	l.Fence()
	if l.PrivateToolsState() == "ready" {
		t.Fatal("late readiness")
	}
	close(g.done)
	l.Close()
}
