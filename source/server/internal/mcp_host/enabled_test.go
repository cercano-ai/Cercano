package mcphost

import (
	"bytes"
	"context"
	"errors"
	"log"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"cercano/source/server/internal/agenttools"
)

func TestManagerStartSkipsDisabledServer(t *testing.T) {
	dir := t.TempDir()
	if err := os.WriteFile(filepath.Join(dir, "mcp.yaml"), []byte("mcpServers:\n  off:\n    command: fixture\n    enabled: false\n"), 0o600); err != nil {
		t.Fatal(err)
	}
	dials := make(chan struct{}, 1)
	m := New(agenttools.NewRegistry(), dir, time.Second)
	m.dialFn = func(context.Context, ServerConfig) (*conn, error) {
		dials <- struct{}{}
		return nil, context.Canceled
	}
	m.Start(t.Context())
	defer m.Stop()
	select {
	case <-dials:
		t.Fatal("disabled server was launched")
	case <-time.After(200 * time.Millisecond):
	}
	if list := m.List(); len(list) != 1 || list[0].State != StateDisabled || list[0].Enabled {
		t.Fatalf("list = %+v", list)
	}
}

func TestManagerSetRegistrationEnabled(t *testing.T) {
	ctx := t.Context()
	m := New(agenttools.NewRegistry(), t.TempDir(), time.Second)
	defer m.Stop()
	dials := 0
	m.dialFn = func(ctx context.Context, _ ServerConfig) (*conn, error) {
		dials++
		return dial(ctx, startTestServer(t, ctx))
	}
	cfg := ServerConfig{Command: "fixture", Args: []string{"arg"}, Env: map[string]string{"KEY": "value"}}
	if err := m.Create(ctx, "test", cfg); err != nil {
		t.Fatal(err)
	}
	path := filepath.Join(m.dir, "mcp.yaml")
	original, err := os.ReadFile(path)
	if err != nil {
		t.Fatal(err)
	}
	first := m.List()[0].RegistrationID

	if err := m.SetRegistrationEnabled(ctx, "test", first, false); err != nil {
		t.Fatal(err)
	}
	off := m.List()[0]
	saved, err := LoadConfig(m.dir)
	if err != nil {
		t.Fatal(err)
	}
	got := saved.Servers["test"]
	if off.State != StateDisabled || off.Enabled || off.RegistrationID == first || len(m.reg.All()) != 0 ||
		got.IsEnabled() || got.Command != "fixture" || got.Args[0] != "arg" || got.Env["KEY"] != "value" {
		t.Fatalf("disable: %+v, saved %+v", off, got)
	}

	// Neither restart path nor a stale request may launch a disabled server.
	if err := m.Restart(ctx, "test"); !errors.Is(err, ErrServerDisabled) {
		t.Fatal(err)
	}
	if _, err := m.RestartRegistration(ctx, "test", off.RegistrationID); !errors.Is(err, ErrServerDisabled) {
		t.Fatal(err)
	}
	for _, id := range []string{"", first} {
		if err := m.SetRegistrationEnabled(ctx, "test", id, true); !errors.Is(err, ErrStaleRegistration) {
			t.Fatal(err)
		}
	}
	if dials != 1 {
		t.Fatalf("dials = %d", dials)
	}

	if err := m.SetRegistrationEnabled(ctx, "test", off.RegistrationID, true); err != nil {
		t.Fatal(err)
	}
	on := m.List()[0]
	restored, err := os.ReadFile(path)
	if err != nil {
		t.Fatal(err)
	}
	if on.State != StateReady || !on.Enabled || on.ToolCount != 1 || dials != 2 || !bytes.Equal(restored, original) {
		t.Fatalf("enable: %+v, dials %d", on, dials)
	}

	// Another writer disabled it on disk: the listed registration is out of date.
	if err := os.WriteFile(path, []byte("mcpServers: {test: {command: fixture, args: [arg], env: {KEY: value}, enabled: false}}"), 0o600); err != nil {
		t.Fatal(err)
	}
	if _, err := m.RestartRegistration(ctx, "test", on.RegistrationID); !errors.Is(err, ErrStaleRegistration) {
		t.Fatal(err)
	}
}

func TestManagerFailedSaveKeepsServerRunning(t *testing.T) {
	ctx := t.Context()
	m := New(agenttools.NewRegistry(), t.TempDir(), time.Second)
	defer m.Stop()
	m.dialFn = func(ctx context.Context, _ ServerConfig) (*conn, error) { return dial(ctx, startTestServer(t, ctx)) }
	// Only mcp.json exists; a dangling mcp.yaml link reads as missing but cannot be written.
	if err := os.WriteFile(filepath.Join(m.dir, "mcp.json"), []byte(`{"mcpServers":{"test":{"command":"fixture"}}}`), 0o600); err != nil {
		t.Fatal(err)
	}
	if err := os.Symlink(filepath.Join(m.dir, "missing", "mcp.yaml"), filepath.Join(m.dir, "mcp.yaml")); err != nil {
		t.Skip(err)
	}
	m.startServer(ctx, "test", ServerConfig{Command: "fixture"})
	before := m.List()[0]
	if err := m.SetRegistrationEnabled(ctx, "test", before.RegistrationID, false); err == nil {
		t.Fatal("save should fail")
	}
	if after := m.List()[0]; after.RegistrationID != before.RegistrationID || !after.Enabled || after.State != StateReady {
		t.Fatalf("after = %+v", after)
	}
}

func TestManagerConnectDoesNotLogLaunchConfig(t *testing.T) {
	var out bytes.Buffer
	previous := log.Writer()
	log.SetOutput(&out)
	defer log.SetOutput(previous)
	m := New(agenttools.NewRegistry(), t.TempDir(), time.Second)
	m.dialFn = func(context.Context, ServerConfig) (*conn, error) { return nil, errors.New("fixture") }
	m.startServer(t.Context(), "test", ServerConfig{
		Command: "private-command", Args: []string{"private-arg"}, Env: map[string]string{"K": "private-env"}})
	if strings.Contains(out.String(), "private-") {
		t.Fatal(out.String())
	}
}
