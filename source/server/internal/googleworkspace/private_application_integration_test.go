//go:build darwin || linux

package googleworkspace

// Offline opt-in acceptance at the retained application/catalog boundary. This
// deliberately does not construct an MCP server/session or call the owner API.
import (
	"bytes"
	"context"
	"errors"
	"net/http"
	"os"
	"path/filepath"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/filelock"
	"cercano/source/server/internal/secrets"
)

// The shared fixture predates Lifecycle's mandatory identity scopes. Adapt only
// its fake-network expected grant set (not admission or production policy).
// The exact source assertion must still be present; preserve all offline guards,
// factory/launcher calls, fallback traps, and per-request identity/token checks.
// This static launcher source contains no credentials or transport metadata.
const applicationFixtureScopeAdapter = `
import sys
from pathlib import Path
path = sys.argv[1]
source = Path(path).read_text()
old = "assert current.granted_scopes == frozenset({SCOPE})"
new = "assert current.granted_scopes == frozenset({SCOPE, 'openid', 'email'})"
assert source.count(old) == 1, 'shared fixture changed: review scope adapter'
sys.argv = [path]
exec(compile(source.replace(old, new), path, 'exec'), {'__name__': '__main__', '__file__': path})
`

type applicationIntegrationStore struct {
	*lifecycleStore
	attempts atomic.Int64
}

func (s *applicationIntegrationStore) AdmitAttempt(ctx context.Context, key, revision string) error {
	s.attempts.Add(1)
	return s.lifecycleStore.AdmitAttempt(ctx, key, revision)
}

func TestPrivateApplicationIntegration(t *testing.T) {
	python := os.Getenv("CERCANO_PRIVATE_UPSTREAM_PYTHON")
	if python == "" {
		t.Skip("offline opt-in: set CERCANO_PRIVATE_UPSTREAM_PYTHON to absolute prepared venv/bin/python; no preparation/install is performed")
	}
	if !filepath.IsAbs(python) {
		t.Fatal("absolute prepared virtualenv Python required")
	}
	if _, err := os.Stat(filepath.Join(filepath.Dir(filepath.Dir(python)), "pyvenv.cfg")); err != nil {
		t.Fatal("prepared virtualenv absent; arrange source preparation separately:", err)
	}
	repo, err := filepath.Abs("../../../..")
	if err != nil {
		t.Fatal(err)
	}
	fixture := filepath.Join(repo, "verification/google-workspace-private/upstream_host_fixture.py")
	if _, err := os.Stat(fixture); err != nil {
		t.Fatal("offline factory fixture absent:", err)
	}
	// Never prepare shared source here. Reject missing/stale factory artifacts
	// rather than accidentally exercising an earlier implementation.
	for _, name := range []string{"private_admission.py", "private_launcher.py", "upstream_strict.py", "workspace_app.py"} {
		prepared, err := os.ReadFile(filepath.Join(repo, "scratch/google-upstream-runtime/strict-copy/cercano_google_strict", name))
		if err != nil {
			t.Fatalf("prepared strict artifact %s absent; arrange serialized preparation separately: %v", name, err)
		}
		current, err := os.ReadFile(filepath.Join(repo, "source/server/integrations/google_workspace", name))
		if err != nil || !bytes.Equal(prepared, current) {
			t.Fatalf("prepared strict artifact %s stale; arrange serialized preparation separately", name)
		}
	}
	for _, mode := range []string{"absent-runtime", "catalog-rejected", "disconnect", "fence", "revision", "close"} {
		t.Run(mode, func(t *testing.T) { privateApplicationIntegrationCase(t, python, fixture, mode) })
	}
}

func privateApplicationIntegrationCase(t *testing.T, python, fixture, mode string) {
	const scope = "https://www.googleapis.com/auth/tasks.readonly"
	// Canonical per-user temp root, subjected to the unmodified production
	// authority/ancestor ACL checks. No unsafe-root or /tmp fallback.
	base, err := filepath.EvalSymlinks(os.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	root, err := os.MkdirTemp(base, "gpa-")
	if err != nil {
		t.Fatal(err)
	}
	info, err := os.Lstat(root)
	if err != nil {
		t.Fatal(err)
	}
	assertDrained := func() {
		t.Helper()
		entries, err := os.ReadDir(root)
		if err != nil {
			t.Fatal(err)
		}
		for _, e := range entries {
			if e.Name() != "transport.lock" {
				t.Errorf("owned child/generation not drained: %s", e.Name())
			}
		}
	}
	t.Cleanup(func() {
		current, err := os.Lstat(root)
		if err != nil || !os.SameFile(info, current) {
			t.Error("authority root identity changed; retained")
			return
		}
		assertDrained()
		_ = os.Remove(filepath.Join(root, "transport.lock"))
		if err := os.Remove(root); err != nil {
			t.Error(err)
		}
	})
	if _, err := filelock.NewPrivateAuthority(root); err != nil {
		t.Fatalf("canonical temporary root rejected by production authority; no bypass: %v", err)
	}
	ctx, cancel := context.WithTimeout(context.Background(), 45*time.Second)
	defer cancel()
	store := &applicationIntegrationStore{lifecycleStore: &lifecycleStore{Store: secrets.NewMemory(), revision: "r"}}
	reg := agenttools.NewRegistry()
	// Synthetic fixture-only approval, never a production policy/default. Static
	// args contain neither credentials nor transport metadata; only fd3 carries it.
	runtime := &PrivateToolRuntime{Root: root, Executable: python, Args: []string{"-I", "-B", "-c", applicationFixtureScopeAdapter, fixture}, Registry: reg, ToolScopes: map[string][]string{"list_task_lists": {scope}}}
	if mode == "absent-runtime" {
		runtime = nil
	}
	if mode == "catalog-rejected" {
		runtime.ToolScopes = map[string][]string{"not_approved": {scope}}
	}
	cfg := enabledConfig()
	cfg.Scopes = []string{"openid", "email", scope}
	var revokes atomic.Int64
	l := NewLifecycle(ctx, cfg, secrets.Options{}, LifecycleDependencies{
		PrivateTools: runtime,
		OpenStore:    func(context.Context, string, secrets.Options) (secrets.Store, error) { return store, nil },
		OpenBrowser:  func(context.Context, string) error { t.Error("unexpected browser/login"); return ErrOAuth },
		Client: &http.Client{Transport: transport(func(r *http.Request) (*http.Response, error) {
			if r.URL.String() == revokeURL {
				revokes.Add(1)
				return response(200, ""), nil
			}
			t.Error("unexpected provider request; offline test permits revocation only")
			return nil, ErrOAuth
		})},
	})
	defer l.Close()
	if l.manager == nil {
		t.Fatal("Lifecycle manager not configured")
	}
	seed(t, l.manager, false)
	if st, err := l.Status(ctx); err != nil || st.State != "connected" {
		t.Fatal("credential status", st.State, err)
	}
	if l.PrivateToolsState() == "ready" || len(reg.All()) != 0 {
		t.Fatal("connected credentials incorrectly imply tool readiness")
	}
	if mode == "absent-runtime" {
		if l.PrivateToolsState() != "setup-required" || !errors.Is(l.StartPrivateTools(ctx), ErrSetupRequired) {
			t.Fatal("absent runtime not setup-required")
		}
		l.Close()
		assertDrained()
		return
	}
	if l.PrivateToolsState() != "unavailable" {
		t.Fatal("configured runtime ready before initialization")
	}
	err = l.StartPrivateTools(ctx)
	if mode == "catalog-rejected" {
		if err == nil || l.PrivateToolsState() == "ready" || len(reg.All()) != 0 {
			t.Fatal("unaudited catalog accepted")
		}
		l.Close()
		assertDrained()
		return
	}
	if err != nil {
		t.Fatalf("actual factory/catalog initialization: %v", err)
	}
	if l.PrivateToolsState() != "ready" {
		t.Fatal("successful initialization not ready")
	}
	tools := reg.All()
	if len(tools) != 1 {
		t.Fatalf("unexpected catalog length: %d", len(tools))
	}
	tool := tools[0]
	origin, ok := tool.(interface{ Origin() agenttools.Origin })
	if !ok || origin.Origin() != agenttools.OriginMCP || tool.Permission() != agenttools.PermW {
		t.Fatal("ordinary MCP permission/origin boundary lost")
	}
	if tool.Name() != "mcp__google-private__list_task_lists" || len(tool.Schema()) == 0 {
		t.Fatal("unexpected discovered tool metadata")
	}
	cached, ok := reg.Get(tool.Name())
	if !ok {
		t.Fatal("discovered tool not registered")
	}
	call := func() (*agenttools.Result, error) {
		t.Helper()
		before := store.attempts.Load()
		result, err := cached.Execute(ctx, []byte(`{}`))
		if store.attempts.Load() != before+1 {
			t.Fatal("expected one fresh admission, no replay")
		}
		return result, err
	}
	result, err := call()
	if err != nil || result == nil || !strings.Contains(result.Text, "offline-call-1") || !strings.Contains(result.Text, "test@example.test") {
		t.Fatal("actual factory/upstream call or admitted identity failed", err)
	}
	// The fixture's second fake Google request returns 401; the adapter must
	// surface its sanitized HTTP-adapter error without refresh or replay.
	if _, err := call(); err == nil || err.Error() != "tool reported an error" {
		t.Fatal("401 error/replay policy", err)
	}
	result, err = call()
	if err != nil || result == nil || !strings.Contains(result.Text, "offline-call-3") {
		t.Fatal("401 replayed or poisoned next explicit call", err)
	}
	switch mode {
	case "disconnect":
		if err := l.Disconnect(ctx); err != nil {
			t.Fatal(err)
		}
		if st, err := l.Status(ctx); err != nil || st.State != "disconnected" {
			t.Fatal("disconnect status", err)
		}
	case "fence":
		l.Fence()
	case "revision":
		// An actual coordinated store publication changes revision while retaining
		// valid identity/scopes. Fresh admission succeeds but generation binding must
		// reject it before HTTP and cancel the owned child, with no restart/replay.
		snapshot, err := store.CredentialSnapshot(ctx, l.manager.key)
		if err != nil {
			t.Fatal(err)
		}
		if err := store.SetAtRevision(ctx, l.manager.key, snapshot.Revision, snapshot.Payload); err != nil {
			t.Fatal(err)
		}
		if _, err := call(); err == nil {
			t.Fatal("old generation accepted changed credential revision")
		}
	case "close":
		l.Close()
	}
	// Fence/revision removal is asynchronous; Close must synchronously drain it.
	deadline := time.NewTimer(5 * time.Second)
	defer deadline.Stop()
	for len(reg.All()) != 0 {
		select {
		case <-deadline.C:
			t.Fatal("catalog not removed after generation cancellation")
		case <-time.After(10 * time.Millisecond):
		}
	}
	if l.PrivateToolsState() == "ready" {
		t.Fatal("canceled generation still ready")
	}
	before := store.attempts.Load()
	if _, err := cached.Execute(ctx, []byte(`{}`)); err == nil {
		t.Fatal("cached removed handle accepted")
	}
	if store.attempts.Load() != before {
		t.Fatal("cached canceled handle reached admission/transport")
	}
	l.Close()
	l.Close()
	assertDrained()
	if len(reg.All()) != 0 {
		t.Fatal("Close retained catalog")
	}
	wantRevokes := int64(0)
	if mode == "disconnect" {
		wantRevokes = 1
	}
	if revokes.Load() != wantRevokes {
		t.Fatal("unexpected revocation (Fence/revision/Close must not revoke)")
	}
}
