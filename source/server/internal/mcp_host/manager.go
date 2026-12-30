// source/server/internal/mcp_host/manager.go
package mcphost

import (
	"context"
	"crypto/rand"
	"errors"
	"log"
	"maps"
	"os"
	"os/exec"
	"path/filepath"
	"slices"
	"strings"
	"sync"
	"time"

	"cercano/source/server/internal/agenttools"

	"github.com/modelcontextprotocol/go-sdk/mcp"
	"gopkg.in/yaml.v3"
)

// ErrServerExists means Create found a hosted or configured name.
var ErrServerExists = errors.New("MCP server already exists")

var ErrStaleRegistration = errors.New("MCP registration missing or changed; refresh the server list")

// ErrServerDisabled means a restart was requested for a disabled server.
var ErrServerDisabled = errors.New("MCP server is disabled; enable it first")

// TransportStdio is the only transport ServerConfig supports.
const TransportStdio = "stdio"

// ServerState describes the lifecycle state of a hosted MCP server.
type ServerState string

const (
	StateWarming  ServerState = "warming"
	StateReady    ServerState = "ready"
	StateFailed   ServerState = "failed"
	StateDisabled ServerState = "disabled" // saved but never launched
)

// ServerStatus is a point-in-time view of one hosted server. It includes the
// launch config (Command/Args/Env) so clients can render server details and
// reconstruct the server if it is later removed.
type ServerStatus struct {
	RegistrationID string
	Name           string
	State          ServerState
	ToolCount      int
	Err            string
	Command        string
	Args           []string
	Env            map[string]string
	Enabled        bool
	Transport      string
}

// serverHandle tracks the live state of one hosted server.
// Lock ordering: Manager.mu must always be acquired before serverHandle.mu.
// Never acquire Manager.mu while holding a serverHandle.mu.
type serverHandle struct {
	registrationID string
	name           string
	cfg            ServerConfig
	mu             sync.Mutex
	conn           *conn
	state          ServerState
	err            string
	tools          []string           // registered tool names (for unregister on remove/restart)
	readyCh        chan struct{}      // closed once state reaches Ready or Failed
	defunct        bool               // set by teardown; goroutine must not register if true
	cancel         context.CancelFunc // cancels the in-flight dialFn/listTools context
}

// Manager connects to external MCP servers, lists their tools, and registers
// them into an agenttools.Registry. Each server lifecycle is independent.
type Manager struct {
	reg        *agenttools.Registry
	dir        string
	callWait   time.Duration
	mutationMu sync.Mutex // serializes lifecycle changes and config read-modify-write; acquired before mu
	mu         sync.Mutex
	servers    map[string]*serverHandle
	dialFn     func(ctx context.Context, cfg ServerConfig) (*conn, error)
}

// New creates a Manager. dir is the config directory (mcp.yaml lives there).
// callWait is how long a tool call blocks waiting for the server to become ready.
func New(reg *agenttools.Registry, dir string, callWait time.Duration) *Manager {
	m := &Manager{
		reg:      reg,
		dir:      dir,
		callWait: callWait,
		servers:  map[string]*serverHandle{},
	}
	m.dialFn = m.stdioDial
	return m
}

// NewWithTransportFactory retains the production manager and protocol while
// supplying an invocation-local transport. A nil factory uses ordinary stdio.
// Non-nil factories must return a fresh transport owned by this manager.
func NewWithTransportFactory(reg *agenttools.Registry, dir string, callWait time.Duration, factory func(context.Context, ServerConfig) (mcp.Transport, error)) *Manager {
	m := New(reg, dir, callWait)
	if factory != nil {
		m.dialFn = func(ctx context.Context, cfg ServerConfig) (*conn, error) {
			transport, err := factory(ctx, cfg)
			if err != nil {
				return nil, err
			}
			return dial(ctx, transport)
		}
	}
	return m
}

// stdioDial launches the configured command and connects over stdin/stdout.
func (m *Manager) stdioDial(ctx context.Context, cfg ServerConfig) (*conn, error) {
	cmd := exec.Command(cfg.Command, cfg.Args...)
	if len(cfg.Env) > 0 {
		env := cmd.Environ()
		for k, v := range cfg.Env {
			env = append(env, k+"="+v)
		}
		cmd.Env = env
	}
	return dial(ctx, &mcp.CommandTransport{Command: cmd})
}

// startServer publishes a server and, if enabled, connects it synchronously.
func (m *Manager) startServer(ctx context.Context, name string, cfg ServerConfig) {
	cctx, h := m.publish(ctx, name, cfg)
	if cfg.IsEnabled() {
		m.connect(cctx, h)
	}
}

// publish reserves the name before background startup can race a mutation.
func (m *Manager) publish(ctx context.Context, name string, cfg ServerConfig) (context.Context, *serverHandle) {
	cfg.Args = slices.Clone(cfg.Args)
	cfg.Env = maps.Clone(cfg.Env)
	h := &serverHandle{registrationID: rand.Text(), name: name, cfg: cfg, state: StateWarming, readyCh: make(chan struct{})}
	if !cfg.IsEnabled() {
		h.state = StateDisabled
		close(h.readyCh) // connect never runs for this handle
	}
	// Derive a cancellable context so teardown can abort a slow dial/listTools.
	// h.cancel is set before publishing h to m.servers, so teardown always finds it set.
	cctx, cancel := context.WithCancel(ctx)
	h.cancel = cancel
	m.mu.Lock()
	m.servers[name] = h
	m.mu.Unlock()
	return cctx, h
}

// connect connects to one server, lists its tools, and registers them.
// Synchronous: callers that want background warm-up invoke it in a goroutine
// (see Start). A failed connect marks the server failed and registers nothing.
//
// readyCh is closed exactly once per handle, on exactly one of three paths:
//   - fail() — dial or listTools returned an error (paths 1 & 2 below)
//   - success, defunct=false — tools registered, state=Ready (path 3)
//   - success, defunct=true — handle was superseded; closes without registering (path 4)
//
// Paths 1/2 are triggered by dialFn/listTools returning an error (including context
// cancellation from teardown calling h.cancel). They return before the h.mu.Lock()
// block, so they never race with paths 3/4. Paths 3 and 4 are mutually exclusive
// inside the same h.mu.Lock() block (if/else). One close per handle, guaranteed.
func (m *Manager) connect(cctx context.Context, h *serverHandle) {
	name, cfg := h.name, h.cfg
	log.Printf("[mcphost] %q: connecting", name) // launch config may contain secrets

	c, err := m.dialFn(cctx, cfg) // path 1 on error
	if err != nil {
		log.Printf("[mcphost] %q: connect failed: %v", name, err)
		h.fail(err)
		return
	}
	tools, err := c.listTools(cctx) // path 2 on error
	if err != nil {
		log.Printf("[mcphost] %q: list tools failed: %v", name, err)
		_ = c.close()
		h.fail(err)
		return
	}

	h.mu.Lock()
	if h.defunct {
		// Path 4: teardown ran while we were connecting. This handle is superseded.
		// Close the conn we just opened and bail — register nothing.
		_ = c.close()
		h.state = StateFailed
		h.err = "superseded during restart"
		close(h.readyCh)
		h.mu.Unlock()
		return
	}
	// Path 3: normal success path.
	h.conn = c
	h.state = StateReady
	var skipped int
	for _, rt := range tools {
		tl := newMCPTool(name, rt, h.ready(m.callWait))
		if err := m.reg.Register(tl); err == nil {
			h.tools = append(h.tools, tl.Name())
		} else {
			skipped++
			log.Printf("[mcphost] %q: skipped tool %q: %v", name, tl.Name(), err)
		}
	}
	log.Printf("[mcphost] %q: ready (%d tools registered, %d skipped)", name, len(h.tools), skipped)
	close(h.readyCh)
	h.mu.Unlock()
}

// fail transitions h to StateFailed and closes readyCh exactly once.
func (h *serverHandle) fail(err error) {
	h.mu.Lock()
	h.state = StateFailed
	h.err = err.Error()
	close(h.readyCh)
	h.mu.Unlock()
}

// ready returns a readyFunc that blocks until this server is ready (or fails /
// times out). In the common path the server is already ready and it returns
// immediately; the wait covers an in-flight reconnect.
func (h *serverHandle) ready(wait time.Duration) readyFunc {
	return func(ctx context.Context) (*conn, error) {
		h.mu.Lock()
		if h.state == StateReady && h.conn != nil {
			c := h.conn
			h.mu.Unlock()
			return c, nil
		}
		ch := h.readyCh
		h.mu.Unlock()

		select {
		case <-ch:
			h.mu.Lock()
			defer h.mu.Unlock()
			if h.state == StateReady && h.conn != nil {
				return h.conn, nil
			}
			return nil, errNoSession
		case <-time.After(wait):
			return nil, errNoSession
		case <-ctx.Done():
			return nil, ctx.Err()
		}
	}
}

// List returns a snapshot of every hosted server's status. It copies the handle
// set under Manager.mu, releases it, then reads each handle under its own
// serverHandle.mu — so a slow handle read never blocks Add/Remove/Restart that
// also need Manager.mu. The two mutexes are never held simultaneously here;
// where both are taken elsewhere the order is always Manager.mu → serverHandle.mu.
func (m *Manager) List() []ServerStatus {
	m.mu.Lock()
	handles := make([]*serverHandle, 0, len(m.servers))
	for _, h := range m.servers {
		handles = append(handles, h)
	}
	m.mu.Unlock()

	out := make([]ServerStatus, 0, len(handles))
	for _, h := range handles {
		h.mu.Lock()
		out = append(out, ServerStatus{
			Name: h.name, RegistrationID: h.registrationID,
			State:     h.state,
			ToolCount: len(h.tools),
			Err:       h.err,
			Command:   h.cfg.Command,
			Args:      slices.Clone(h.cfg.Args),
			Env:       maps.Clone(h.cfg.Env),
			Enabled:   h.cfg.IsEnabled(),
			Transport: TransportStdio,
		})
		h.mu.Unlock()
	}
	return out
}

// Stop tears down every hosted server: cancels in-flight connects, closes
// connections, and unregisters their tools. Safe to call once at agent exit.
func (m *Manager) Stop() {
	m.mutationMu.Lock()
	defer m.mutationMu.Unlock()

	m.mu.Lock()
	handles := make([]*serverHandle, 0, len(m.servers))
	for _, h := range m.servers {
		handles = append(handles, h)
	}
	m.servers = map[string]*serverHandle{}
	m.mu.Unlock()
	for _, h := range handles {
		m.teardown(h)
	}
}

// Start connects to every enabled server in the background. Returns
// immediately; tools appear in the registry as each server finishes listing.
func (m *Manager) Start(ctx context.Context) {
	m.mutationMu.Lock()
	defer m.mutationMu.Unlock()

	cfg, err := LoadConfig(m.dir)
	if err != nil {
		log.Printf("mcphost: load config: %v", err)
	}
	for name, sc := range cfg.Servers {
		if m.hosted(name) { // A concurrent Add or Create may have completed first.
			continue
		}
		cctx, h := m.publish(ctx, name, sc)
		if sc.IsEnabled() {
			go m.connect(cctx, h)
		}
	}
}

func (m *Manager) hosted(name string) bool {
	m.mu.Lock()
	defer m.mu.Unlock()
	_, ok := m.servers[name]
	return ok
}

// Create rejects duplicates before launching a process or changing any state.
func (m *Manager) Create(ctx context.Context, name string, cfg ServerConfig) error {
	m.mutationMu.Lock()
	defer m.mutationMu.Unlock()

	if m.hosted(name) {
		return ErrServerExists
	}
	c, err := LoadConfig(m.dir)
	if err != nil {
		return err
	}
	if _, configured := c.Servers[name]; configured {
		return ErrServerExists
	}

	m.startServer(ctx, name, cfg)
	c.Servers[name] = cfg
	return m.writeYAML(c)
}

// Add connects a new server now and persists it to mcp.yaml.
// If a server with the same name already exists, it is torn down before the
// new one starts (prevents a leaked connection and orphaned tool registrations).
func (m *Manager) Add(ctx context.Context, name string, cfg ServerConfig) error {
	m.mutationMu.Lock()
	defer m.mutationMu.Unlock()

	log.Printf("[mcphost] Add %q requested", name)
	m.mu.Lock()
	old := m.servers[name]
	m.mu.Unlock()
	if old != nil {
		log.Printf("[mcphost] %q: replacing existing server", name)
		m.teardown(old)
		m.mu.Lock()
		delete(m.servers, name)
		m.mu.Unlock()
	}
	m.startServer(ctx, name, cfg)
	if err := m.persistAdd(name, cfg); err != nil {
		log.Printf("[mcphost] %q: persist config failed: %v", name, err)
		return err
	}
	// Surface the connection outcome so an add that landed a failed server is
	// not silently reported as success by the RPC layer.
	if st := m.status(name); st != nil && st.State == StateFailed {
		log.Printf("[mcphost] Add %q: server registered but failed to connect: %s", name, st.Err)
	}
	return nil
}

// status returns a point-in-time snapshot for one server, or nil if unknown.
func (m *Manager) status(name string) *ServerStatus {
	for _, st := range m.List() {
		if st.Name == name {
			s := st
			return &s
		}
	}
	return nil
}

// checkRegistrationLocked checks the effective launch config as well as the
// hosted instance. Hold mutationMu from this check through the mutation.
func (m *Manager) checkRegistrationLocked(name, id string) (Config, error) {
	m.mu.Lock()
	h := m.servers[name]
	m.mu.Unlock()
	if strings.TrimSpace(name) == "" || id == "" || h == nil || h.registrationID != id {
		return Config{}, ErrStaleRegistration
	}
	c, err := LoadConfig(m.dir)
	sc, ok := c.Servers[name]
	if err != nil || !ok || sc.Command != h.cfg.Command || !slices.Equal(sc.Args, h.cfg.Args) || !maps.Equal(sc.Env, h.cfg.Env) || sc.IsEnabled() != h.cfg.IsEnabled() {
		return Config{}, ErrStaleRegistration
	}
	return c, nil
}

func (m *Manager) RemoveRegistration(ctx context.Context, name, id string) error {
	m.mutationMu.Lock()
	defer m.mutationMu.Unlock()
	c, err := m.checkRegistrationLocked(name, id)
	if err != nil {
		return err
	}
	delete(c.Servers, name)
	if err := m.writeYAML(c); err != nil {
		return err
	}
	m.removeLocked(name)
	return nil
}

func (m *Manager) RestartRegistration(ctx context.Context, name, id string) (int, error) {
	m.mutationMu.Lock()
	defer m.mutationMu.Unlock()
	if _, err := m.checkRegistrationLocked(name, id); err != nil {
		return 0, err
	}
	if err := m.restartLocked(ctx, name); err != nil {
		return 0, err
	}
	return m.status(name).ToolCount, nil
}

// SetRegistrationEnabled saves the setting before starting or stopping the
// server, so a failed write never leaves a launch the config does not allow.
func (m *Manager) SetRegistrationEnabled(ctx context.Context, name, id string, enabled bool) error {
	m.mutationMu.Lock()
	defer m.mutationMu.Unlock()
	c, err := m.checkRegistrationLocked(name, id)
	if err != nil {
		return err
	}
	cfg := c.Servers[name]
	if cfg.IsEnabled() == enabled {
		return nil
	}
	cfg.Enabled = nil
	if !enabled {
		cfg.Enabled = &enabled
	}
	c.Servers[name] = cfg
	if err := m.writeYAML(c); err != nil {
		return err
	}
	log.Printf("[mcphost] %q: enabled=%t", name, enabled)
	m.removeLocked(name)
	m.startServer(ctx, name, cfg)
	return nil
}

// Remove stops a server, unregisters its tools, and drops it from mcp.yaml.
func (m *Manager) Remove(ctx context.Context, name string) error {
	m.mutationMu.Lock()
	defer m.mutationMu.Unlock()

	m.removeLocked(name)
	return m.persistRemove(name)
}

func (m *Manager) removeLocked(name string) {
	log.Printf("[mcphost] %q: stopping", name)
	m.mu.Lock()
	h := m.servers[name]
	delete(m.servers, name)
	m.mu.Unlock()
	if h != nil {
		m.teardown(h)
	}
}

// Restart stops a server (keeping its config) and reconnects it.
func (m *Manager) Restart(ctx context.Context, name string) error {
	m.mutationMu.Lock()
	defer m.mutationMu.Unlock()
	return m.restartLocked(ctx, name)
}

func (m *Manager) restartLocked(ctx context.Context, name string) error {
	m.mu.Lock()
	h := m.servers[name]
	m.mu.Unlock()
	if h == nil {
		log.Printf("[mcphost] Restart %q: no such server", name)
		return os.ErrNotExist
	}
	if !h.cfg.IsEnabled() {
		return ErrServerDisabled
	}
	log.Printf("[mcphost] Restart %q requested", name)
	cfg := h.cfg
	m.teardown(h)
	m.mu.Lock()
	delete(m.servers, name)
	m.mu.Unlock()
	m.startServer(ctx, name, cfg)
	return nil
}

// teardown unregisters a server's tools and closes its connection.
// It marks h.defunct and cancels h's dial/listTools context so any in-flight
// connect goroutine for this handle will bail without registering. The tool
// names and connection are captured under h.mu, then the lock is released before
// the per-tool Unregister calls (which take the registry lock) and the conn
// close — so a concurrent ready() on this handle isn't stalled for the whole
// teardown. Marking defunct under the lock first guarantees the in-flight
// goroutine can't register new tools after this snapshot.
func (m *Manager) teardown(h *serverHandle) {
	h.mu.Lock()
	h.defunct = true
	if h.cancel != nil {
		h.cancel()
	}
	tools := h.tools
	h.tools = nil
	c := h.conn
	h.conn = nil
	h.mu.Unlock()

	for _, name := range tools {
		m.reg.Unregister(name)
	}
	if c != nil {
		_ = c.close()
	}
}

func (m *Manager) persistAdd(name string, cfg ServerConfig) error {
	c, _ := LoadConfig(m.dir)
	if c.Servers == nil {
		c.Servers = map[string]ServerConfig{}
	}
	c.Servers[name] = cfg
	return m.writeYAML(c)
}

func (m *Manager) persistRemove(name string) error {
	c, _ := LoadConfig(m.dir)
	delete(c.Servers, name)
	return m.writeYAML(c)
}

func (m *Manager) writeYAML(c Config) error {
	data, err := yaml.Marshal(c)
	if err != nil {
		return err
	}
	if err := os.MkdirAll(m.dir, 0o755); err != nil {
		return err
	}
	return os.WriteFile(filepath.Join(m.dir, "mcp.yaml"), data, 0o644)
}
