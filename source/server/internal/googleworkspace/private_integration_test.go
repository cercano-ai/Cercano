package googleworkspace

// Opt-in synthetic cross-component test. No production assembly or keychain.
import (
	"context"
	"encoding/json"
	"net/http"
	"os"
	"path/filepath"
	"sync"
	"testing"
	"time"

	"cercano/source/server/internal/filelock"
	mcphost "cercano/source/server/internal/mcp_host"
	"github.com/modelcontextprotocol/go-sdk/mcp"
)

func TestPrivateTemporaryRootProbe(t *testing.T) {
	base, err := filepath.EvalSymlinks(os.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	root, err := os.MkdirTemp(base, "gph-probe-")
	if err != nil {
		t.Fatal(err)
	}
	defer os.Remove(root)
	if _, err := filelock.NewPrivateAuthority(root); err != nil {
		t.Fatalf("canonical temporary root rejected by production authority: %v", err)
	}
	t.Logf("production PrivateAuthority accepted canonical temporary root %s", root)
}

func TestPrivateHostIntegration(t *testing.T) {
	python := os.Getenv("CERCANO_PRIVATE_HOST_PYTHON")
	if python == "" {
		t.Skip("opt-in offline pinned FastMCP venv: set CERCANO_PRIVATE_HOST_PYTHON to absolute venv/bin/python")
	}
	if !filepath.IsAbs(python) {
		t.Fatal("absolute venv Python required")
	}
	if _, err := os.Stat(filepath.Join(filepath.Dir(filepath.Dir(python)), "pyvenv.cfg")); err != nil {
		t.Fatal("explicit virtualenv required")
	}
	fixture, err := filepath.Abs("../../../../verification/google-workspace-private/host_fixture.py")
	if err != nil {
		t.Fatal(err)
	}
	// Match mcp_host's privateTestRoot: canonicalize the per-user temporary
	// directory, then require unchanged production ownership/ACL validation.
	// An unsafe temporary directory fails closed; there is no /tmp fallback.
	base, err := filepath.EvalSymlinks(os.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	root, err := os.MkdirTemp(base, "gph-")
	if err != nil {
		t.Fatal(err)
	}
	info, err := os.Lstat(root)
	if err != nil {
		t.Fatal(err)
	}
	clean := func() {
		entries, e := os.ReadDir(root)
		if e != nil {
			t.Fatal(e)
		}
		for _, entry := range entries {
			if entry.Name() != "transport.lock" {
				t.Fatal("owned generation not drained")
			}
		}
	}
	t.Cleanup(func() {
		current, e := os.Lstat(root)
		if e != nil || !os.SameFile(info, current) {
			t.Error("root identity changed; retained")
			return
		}
		clean()
		_ = os.Remove(filepath.Join(root, "transport.lock"))
		if e := os.Remove(root); e != nil {
			t.Error(e)
		}
	})
	if _, e := filelock.NewPrivateAuthority(root); e != nil {
		t.Fatalf("canonical temporary root rejected by production authority (including ancestor ACLs); no trust bypass: %v", e)
	}
	ctx, cancel := context.WithTimeout(context.Background(), 45*time.Second)
	defer cancel()
	store := newAdmissionStore()
	manager := manager(t, store, func(r *http.Request) (*http.Response, error) {
		if r.URL.String() == revokeURL {
			return response(200, ""), nil
		}
		if r.URL.String() == tokenURL {
			return response(200, `{"access_token":"new-access","token_type":"Bearer","expires_in":3600}`), nil
		}
		t.Error("unexpected provider operation (mock only)")
		return nil, ErrOAuth
	})
	seed(t, manager, false)
	var mu sync.Mutex
	var binding *PrivateMetadataBinding
	var generation string
	nonces := map[string]bool{}
	attempts, encoded := 0, 0
	cfg := mcphost.OwnedPrivateConfig{Root: root, Executable: python, Args: []string{"-I", "-B", fixture}}
	cfg.Resolver = func(ctx context.Context, a mcphost.PrivateAttempt) (mcphost.PrivateAdmission, error) {
		mu.Lock()
		defer mu.Unlock()
		attempts++
		if nonces[a.AttemptID] {
			t.Error("attempt nonce reused")
		}
		nonces[a.AttemptID] = true
		snapshot, e := manager.AdmitAccess(ctx)
		if e != nil {
			return mcphost.PrivateAdmission{}, e
		}
		if binding == nil {
			generation = a.Generation
			binding, e = NewPrivateMetadataBinding("test", generation, snapshot)
			if e != nil {
				return mcphost.PrivateAdmission{}, e
			}
		}
		admission, e := binding.Encode(snapshot, a, time.Now())
		if e == nil {
			encoded++
		}
		return admission, e
	}
	// Current public owned API is StartOwnedPrivateHTTP (no LaunchOwnedPrivateHTTP exists).
	owned, err := mcphost.StartOwnedPrivateHTTP(ctx, cfg)
	if err != nil {
		t.Fatal("private startup failed")
	}
	defer owned.Close()
	client := mcp.NewClient(&mcp.Implementation{Name: "offline-host-integration", Version: "1"}, nil)
	session, err := client.Connect(ctx, owned.Transport(), nil)
	if err != nil {
		t.Fatal("actual MCP initialization failed")
	}
	defer session.Close()
	if _, err := session.ListTools(ctx, nil); err != nil {
		t.Fatal("discovery failed")
	}
	call := func(mutate, fail bool) *mcp.CallToolResult {
		t.Helper()
		mu.Lock()
		g := generation
		before := attempts
		admittedBefore := store.admissions
		mu.Unlock()
		result, e := session.CallTool(ctx, &mcp.CallToolParams{Name: "inspect_private_request", Arguments: map[string]any{"generation": g, "mutate": mutate, "fail": fail}})
		mu.Lock()
		after := attempts
		mu.Unlock()
		if e != nil || after != before+1 || store.admissions != admittedBefore+1 {
			t.Fatal("call failed or automatic replay/fresh admission violation")
		}
		return result
	}
	check := func(result *mcp.CallToolResult, mutations int) {
		t.Helper()
		if result.IsError {
			t.Fatal("synthetic tool failed")
		}
		var out struct {
			Mutations int  `json:"mutations"`
			Fresh     bool `json:"fresh_context"`
			Exact     bool `json:"exact_metadata"`
		}
		raw, _ := json.Marshal(result.StructuredContent)
		if json.Unmarshal(raw, &out) != nil || out.Mutations != mutations || !out.Fresh || !out.Exact {
			t.Fatal("child safe equality/counter proof failed")
		}
	}
	check(call(false, false), 0)
	check(call(true, false), 1)
	if !call(true, true).IsError {
		t.Fatal("expected synthetic post-mutation failure")
	}
	check(call(false, false), 2) // Failure was not automatically replayed.
	// Real refresh commits a different revision; rebinding this child is forbidden.
	manager.mu.Lock()
	now := time.Now()
	manager.now = func() time.Time { return now.Add(2 * time.Hour) }
	manager.mu.Unlock()
	mu.Lock()
	before := encoded
	mu.Unlock()
	_, err = session.CallTool(ctx, &mcp.CallToolParams{Name: "inspect_private_request", Arguments: map[string]any{"generation": generation, "mutate": true}})
	if err == nil {
		t.Fatal("refreshed revision accepted by old child")
	}
	mu.Lock()
	if encoded != before {
		t.Error("revision mismatch reached remote")
	}
	mu.Unlock()
	if store.revision != "rn" {
		t.Fatal("real coordinated refresh not published")
	}
	if err := manager.Disconnect(ctx); err != nil {
		t.Fatal("mock disconnect failed")
	}
	if _, err := manager.AdmitAccess(ctx); err == nil {
		t.Fatal("disconnect admitted later access")
	}
	_, err = session.CallTool(ctx, &mcp.CallToolParams{Name: "inspect_private_request", Arguments: map[string]any{"generation": generation}})
	if err == nil {
		t.Fatal("disconnected request accepted")
	}
	_ = session.Close()
	_ = owned.Close()
	clean()
	// Close is idempotent and synchronous; pre-cancel and mid-startup cannot publish a child.
	_ = owned.Close()
	for _, delay := range []time.Duration{0, 1500 * time.Millisecond} {
		startup, stop := context.WithCancel(ctx)
		if delay == 0 {
			stop()
		} else {
			timer := time.AfterFunc(delay, stop)
			defer timer.Stop()
		}
		slow := cfg
		slow.Args = append(append([]string{}, cfg.Args...), "slow")
		child, e := mcphost.StartOwnedPrivateHTTP(startup, slow)
		stop()
		if child != nil {
			_ = child.Close()
			t.Fatal("canceled startup published child")
		}
		if e == nil {
			t.Fatal("canceled startup succeeded")
		}
		clean()
	}
}
