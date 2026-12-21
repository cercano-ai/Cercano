// source/server/internal/mcp_host/manager_test.go
package mcphost

import (
	"context"
	"errors"
	"os"
	"path/filepath"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"cercano/source/server/internal/agenttools"
)

func TestManagerRegistersToolsOnStart(t *testing.T) {
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()

	reg := agenttools.NewRegistry()
	m := New(reg, t.TempDir(), time.Second)
	// Inject in-memory dial: ignore cfg, connect to a live test server.
	m.dialFn = func(ctx context.Context, _ ServerConfig) (*conn, error) {
		return dial(ctx, startTestServer(t, ctx))
	}

	m.startServer(ctx, "test", ServerConfig{Command: "ignored"})

	if _, ok := reg.Get("mcp__test__echo"); !ok {
		t.Fatalf("echo tool not registered; have %d tools", len(reg.All()))
	}
	st := m.List()
	if len(st) != 1 || st[0].State != StateReady || st[0].ToolCount != 1 {
		t.Fatalf("status = %+v", st)
	}
}

func TestManagerMarksFailedOnDialError(t *testing.T) {
	reg := agenttools.NewRegistry()
	m := New(reg, t.TempDir(), time.Second)
	m.dialFn = func(ctx context.Context, _ ServerConfig) (*conn, error) {
		return nil, context.DeadlineExceeded
	}
	m.startServer(context.Background(), "broken", ServerConfig{Command: "x"})

	st := m.List()
	if len(st) != 1 || st[0].State != StateFailed {
		t.Fatalf("want failed, got %+v", st)
	}
	if len(reg.All()) != 0 {
		t.Fatalf("failed server must register no tools")
	}
}

func TestManagerRestartReregisters(t *testing.T) {
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	reg := agenttools.NewRegistry()
	m := New(reg, t.TempDir(), time.Second)
	m.dialFn = func(ctx context.Context, _ ServerConfig) (*conn, error) {
		return dial(ctx, startTestServer(t, ctx))
	}
	m.startServer(ctx, "test", ServerConfig{Command: "x"})
	if _, ok := reg.Get("mcp__test__echo"); !ok {
		t.Fatal("precondition: echo registered")
	}
	if err := m.Restart(ctx, "test"); err != nil {
		t.Fatal(err)
	}
	if _, ok := reg.Get("mcp__test__echo"); !ok {
		t.Fatal("echo should be re-registered after restart")
	}
}

func TestManagerRemoveUnregisters(t *testing.T) {
	ctx := context.Background()
	reg := agenttools.NewRegistry()
	m := New(reg, t.TempDir(), time.Second)
	m.dialFn = func(ctx context.Context, _ ServerConfig) (*conn, error) {
		return dial(ctx, startTestServer(t, ctx))
	}
	m.startServer(ctx, "test", ServerConfig{Command: "x"})
	if err := m.Remove(ctx, "test"); err != nil {
		t.Fatal(err)
	}
	if _, ok := reg.Get("mcp__test__echo"); ok {
		t.Fatal("echo should be gone after remove")
	}
	if len(m.List()) != 0 {
		t.Fatal("server should be dropped from status")
	}
}

// TestManagerDefunctHandleRegistersNothing reproduces the restart-during-warm-window
// race deterministically. The first dialFn call blocks on a channel; Restart is called
// while the goroutine is parked inside the dial, marking the handle defunct and
// cancelling its context. When the dial unblocks (via ctx cancellation), the old
// goroutine calls fail() and exits without registering. The registry ends up with
// exactly one echo registration from the new handle started by Restart.
func TestManagerDefunctHandleRegistersNothing(t *testing.T) {
	ctx := context.Background()
	reg := agenttools.NewRegistry()
	m := New(reg, t.TempDir(), time.Second)

	// published is closed when the first dial is entered (h is in m.servers by then).
	// released is a belt-and-suspenders fallback in case cancel didn't fire.
	published := make(chan struct{})
	released := make(chan struct{})
	var once sync.Once

	m.dialFn = func(ctx context.Context, _ ServerConfig) (*conn, error) {
		first := false
		once.Do(func() { first = true })
		if first {
			close(published) // h is now in m.servers; signal main goroutine
			select {
			case <-ctx.Done():
				return nil, ctx.Err() // torn down by teardown's h.cancel()
			case <-released:
				// fallback: proceed to connect (shouldn't normally be needed)
			}
		}
		return dial(ctx, startTestServer(t, ctx))
	}

	// Launch first startServer in background (simulates Start()).
	done := make(chan struct{})
	go func() {
		defer close(done)
		m.startServer(ctx, "test", ServerConfig{Command: "x"})
	}()

	// Wait until the goroutine is parked inside dialFn (h is published to m.servers).
	<-published

	// Restart: marks old handle defunct, cancels its context, then starts a new handle
	// synchronously. By the time Restart returns the new handle's tools are registered.
	if err := m.Restart(ctx, "test"); err != nil {
		t.Fatalf("Restart: %v", err)
	}

	// Belt-and-suspenders: unblock the old dial in case cancel didn't propagate.
	close(released)
	// Wait for the old goroutine to finish.
	<-done

	// Registry must have exactly one echo tool — from the new handle only.
	if _, ok := reg.Get("mcp__test__echo"); !ok {
		t.Fatal("echo tool should be registered by the new handle")
	}
	if n := len(reg.All()); n != 1 {
		t.Fatalf("want exactly 1 tool in registry; got %d", n)
	}
}

func TestManagerCreateHosted(t *testing.T) {
	ctx := context.Background()
	m := New(agenttools.NewRegistry(), t.TempDir(), time.Second)
	defer m.Stop()
	dials := 0
	m.dialFn = func(ctx context.Context, _ ServerConfig) (*conn, error) {
		dials++
		return dial(ctx, startTestServer(t, ctx))
	}
	// Protect a live handle even with no config on disk.
	m.startServer(ctx, "test", ServerConfig{Command: "original"})
	old := m.servers["test"]
	replacement := ServerConfig{Command: "replacement"}
	if err := m.Create(ctx, "test", replacement); !errors.Is(err, ErrServerExists) {
		t.Fatalf("duplicate: %v", err)
	}
	if dials != 1 || m.servers["test"] != old || old.defunct || old.state != StateReady {
		t.Fatal("duplicate disturbed live server")
	}
	if _, ok := m.reg.Get("mcp__test__echo"); !ok {
		t.Fatal("lost original tool")
	}
	if _, err := os.Stat(filepath.Join(m.dir, "mcp.yaml")); !os.IsNotExist(err) {
		t.Fatalf("unexpected config: %v", err)
	}
	if err := m.Add(ctx, "test", replacement); err != nil {
		t.Fatal(err)
	}
	if dials != 2 || !old.defunct || m.status("test").Command != "replacement" {
		t.Fatal("legacy Add did not replace")
	}
}

func TestManagerCreatePersisted(t *testing.T) {
	for _, tc := range []struct {
		file, data string
		duplicate  bool
	}{
		{"mcp.yaml", "# preserve\nmcpServers:\n  test:\n    command: original\n", true},
		{"mcp.json", `{"mcpServers":{"test":{"command":"original"}}}`, true},
		{"mcp.yaml", "[invalid", false},
	} {
		t.Run(tc.file, func(t *testing.T) {
			m := New(agenttools.NewRegistry(), t.TempDir(), time.Second)
			m.dialFn = func(context.Context, ServerConfig) (*conn, error) { t.Fatal("unexpected dial"); return nil, nil }
			path := filepath.Join(m.dir, tc.file)
			if err := os.WriteFile(path, []byte(tc.data), 0600); err != nil {
				t.Fatal(err)
			}
			err := m.Create(context.Background(), "test", ServerConfig{Command: "other"})
			if err == nil || errors.Is(err, ErrServerExists) != tc.duplicate {
				t.Fatalf("create: %v", err)
			}
			data, err := os.ReadFile(path)
			if err != nil || string(data) != tc.data || len(m.List()) != 0 {
				t.Fatalf("changed config or manager: %q, %v", data, err)
			}
			if files, err := os.ReadDir(m.dir); err != nil || len(files) != 1 {
				t.Fatalf("unexpected files: %v, %v", files, err)
			}
		})
	}
}

func TestManagerCreateConcurrent(t *testing.T) {
	m := New(agenttools.NewRegistry(), t.TempDir(), time.Second)
	defer m.Stop()
	var dials atomic.Int32
	m.dialFn = func(context.Context, ServerConfig) (*conn, error) { dials.Add(1); return nil, context.DeadlineExceeded }
	start := make(chan struct{})
	type result struct {
		name, command string
		err           error
	}
	results := make(chan result, 4)
	for _, name := range []string{"one", "two"} {
		for _, command := range []string{"a", "b"} {
			go func() {
				<-start
				results <- result{name, command, m.Create(context.Background(), name, ServerConfig{Command: command})}
			}()
		}
	}
	close(start)
	winners := map[string]string{}
	for range 4 {
		r := <-results
		if r.err == nil {
			winners[r.name] = r.command
		} else if !errors.Is(r.err, ErrServerExists) {
			t.Errorf("unexpected error: %v", r.err)
		}
	}
	cfg, err := LoadConfig(m.dir)
	if err != nil || len(winners) != 2 || len(cfg.Servers) != 2 || dials.Load() != 2 {
		t.Fatalf("winners=%v config=%v err=%v dials=%d", winners, cfg, err, dials.Load())
	}
	for name, command := range winners {
		if st := m.status(name); st == nil || st.Command != command || cfg.Servers[name].Command != command {
			t.Errorf("winner %s/%s not preserved", name, command)
		}
	}
}

func TestManagerGuardedRegistration(t *testing.T) {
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
	old := m.List()[0].RegistrationID
	if err := m.Add(ctx, "test", cfg); err != nil {
		t.Fatal(err)
	}
	current := m.List()[0]
	id := current.RegistrationID
	if old == "" || id == "" || old == id {
		t.Fatal("same-config replacement reused registration")
	}
	// Neither caller-owned nor listed config should alias the hosted snapshot.
	cfg.Args[0] = "changed"
	current.Env["KEY"] = "changed"
	path := filepath.Join(m.dir, "mcp.yaml")
	read := func() string {
		t.Helper()
		b, err := os.ReadFile(path)
		if err != nil {
			t.Fatal(err)
		}
		return string(b)
	}
	write := func(data string) {
		t.Helper()
		if err := os.WriteFile(path, []byte(data), 0600); err != nil {
			t.Fatal(err)
		}
	}
	original := read()
	reject := func(token string) {
		t.Helper()
		before := read()
		if err := m.RemoveRegistration(ctx, "test", token); !errors.Is(err, ErrStaleRegistration) {
			t.Fatalf("remove: %v", err)
		}
		if _, err := m.RestartRegistration(ctx, "test", token); !errors.Is(err, ErrStaleRegistration) {
			t.Fatalf("restart: %v", err)
		}
		if _, ok := m.reg.Get("mcp__test__echo"); !ok || dials != 2 || read() != before || m.List()[0].RegistrationID != id {
			t.Fatal("rejection changed hosted or persisted state")
		}
	}
	reject("")
	reject(old)
	for _, data := range []string{"mcpServers: [", "mcpServers: {}", "mcpServers: {test: {command: other, args: [arg], env: {KEY: value}}}", "mcpServers: {test: {command: fixture, args: [changed], env: {KEY: value}}}", "mcpServers: {test: {command: fixture, args: [arg], env: {KEY: changed}}}"} {
		write(data)
		reject(id)
	}
	write(original)
	if count, err := m.RestartRegistration(ctx, "test", id); err != nil || count == 0 || dials != 3 {
		t.Fatal(count, err)
	}
	next := m.List()[0].RegistrationID
	if next == id || read() != original {
		t.Fatal("restart must rotate ID without rewriting config")
	}
	if err := m.RemoveRegistration(ctx, "test", next); err != nil {
		t.Fatal(err)
	}
	persisted, err := LoadConfig(m.dir)
	if err != nil || len(persisted.Servers) != 0 || len(m.List()) != 0 || len(m.reg.All()) != 0 {
		t.Fatal("remove did not clear registration", err)
	}
}

func TestManagerConcurrentGuardedRegistration(t *testing.T) {
	ctx := t.Context()
	m := New(agenttools.NewRegistry(), t.TempDir(), time.Second)
	defer m.Stop()
	m.dialFn = func(context.Context, ServerConfig) (*conn, error) { return nil, errors.New("fixture") }
	if err := m.Add(ctx, "test", ServerConfig{Command: "fixture"}); err != nil {
		t.Fatal(err)
	}
	id := m.List()[0].RegistrationID
	results := make(chan error, 2)
	go func() { results <- m.RemoveRegistration(ctx, "test", id) }()
	go func() { _, err := m.RestartRegistration(ctx, "test", id); results <- err }()
	first, second := <-results, <-results
	if first != nil {
		first, second = second, first
	}
	if first != nil || !errors.Is(second, ErrStaleRegistration) {
		t.Fatalf("want one success and one stale rejection: %v, %v", first, second)
	}
}
