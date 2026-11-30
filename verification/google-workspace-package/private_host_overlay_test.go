package googleworkspace

// Opt-in synthetic cross-component test. No production assembly or keychain.
import (
	"context"
	"net/http"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"testing"
	"time"

	"cercano/source/server/internal/filelock"
	mcphost "cercano/source/server/internal/mcp_host"
	"github.com/modelcontextprotocol/go-sdk/mcp"
)

func TestInstalledPrivateBundle(t *testing.T) {
	python := os.Getenv("CERCANO_BUNDLE_TEST_HOST_PYTHON")
	if python == "" { t.Skip("opt-in installed private bundle") }
	fixture := os.Getenv("CERCANO_BUNDLE_TEST_BOOTSTRAP")
	for _, missing := range []bool{false} {
		name := "success-401-disconnect"
		if missing {
			name = "missing-scope"
		}
		t.Run(name, func(t *testing.T) { installedPrivateBundleCase(t, python, fixture, missing) })
	}
}

func installedPrivateBundleCase(t *testing.T, python, fixture string, missing bool) {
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
	manager.config.Scopes = []string{"https://www.googleapis.com/auth/tasks.readonly", "https://www.googleapis.com/auth/tasks", "https://www.googleapis.com/auth/calendar.readonly", "https://www.googleapis.com/auth/calendar"}
	if missing {
		manager.config.Scopes = []string{"scope-a"}
	}
	seed(t, manager, false)
	var mu sync.Mutex
	var binding *PrivateMetadataBinding

	var gate bool
	entered, release := make(chan struct{}), make(chan struct{})
	nonces := map[string]bool{}
	attempts, encoded := 0, 0
	cfg := mcphost.OwnedPrivateConfig{Root: root, Executable: python, Args: []string{"-I", "-B", fixture, os.Getenv("CERCANO_BUNDLE_TEST_ROOT"), os.Getenv("CERCANO_BUNDLE_TEST_ANCHOR"), os.Getenv("CERCANO_BUNDLE_TEST_JOURNAL"), os.Getenv("CERCANO_BUNDLE_TEST_MODE"), root}}
	if missing {
		cfg.Args = append(cfg.Args, "missing")
	}
	cfg.Resolver = func(ctx context.Context, a mcphost.PrivateAttempt) (mcphost.PrivateAdmission, error) {
		mu.Lock()
		defer mu.Unlock()
		attempts++
		if nonces[a.AttemptID] {
			t.Error("attempt nonce reused")
		}
		nonces[a.AttemptID] = true
		if gate {
			gate = false
			close(entered)
			mu.Unlock()
			select { case <-release: case <-ctx.Done(): }
			mu.Lock()
		}
		snapshot, e := manager.AdmitAccess(ctx)
		if e != nil {
			return mcphost.PrivateAdmission{}, e
		}
		if binding == nil {
			binding, e = NewPrivateMetadataBinding("test", a.Generation, snapshot)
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
	tools, err := session.ListTools(ctx, nil)
	if err != nil || len(tools.Tools) != 5 {
		t.Fatal("unexpected tool inventory", err)
	}
	call := func() (*mcp.CallToolResult, error) {
		mu.Lock()
		before := attempts
		mu.Unlock()
		result, err := session.CallTool(ctx, &mcp.CallToolParams{Name: "list_task_lists", Arguments: map[string]any{}})
		mu.Lock()
		after := attempts
		mu.Unlock()
		if after != before+1 {
			t.Fatal("automatic host replay")
		}
		return result, err
	}
	text := func(r *mcp.CallToolResult) string {
		var out string
		for _, c := range r.Content {
			if c, ok := c.(*mcp.TextContent); ok {
				out += c.Text
			}
		}
		return out
	}
	if os.Getenv("CERCANO_BUNDLE_TEST_MODE") == "shell" {
		// Exact shell launcher catalog only; never sends real HTTPS.
	} else if missing {
		r, e := call()
		if e != nil || !r.IsError {
			t.Fatal("missing scope accepted", e)
		}
	} else {
		r, e := call()
		if e != nil || r.IsError || !strings.Contains(text(r), "offline-call-1") || !strings.Contains(text(r), "test@example.test") {
			t.Fatal("actual upstream result failed", e, r, text(r))
		}
		r, e = call()
		if e != nil || !r.IsError || text(r) != "Strict-mode credential unavailable." {
			t.Fatal("401 fixed copy failed", e, r)
		}
		r, e = call()
		if e != nil || r.IsError || !strings.Contains(text(r), "offline-call-3") {
			t.Fatal("401 retried or fallback invoked", e, r)
		}
		r, e = call()
		if e != nil || !r.IsError { t.Fatal("synthetic drop not terminal", e, r) }
		r, e = call()
		if e != nil || r.IsError || !strings.Contains(text(r), "offline-call-5") { t.Fatal("drop replayed", e, r) }
	}
	// A request already waiting in host admission must not cross disconnect.
	mu.Lock()
	gate = true
	lateBefore := encoded
	mu.Unlock()
	lateDone := make(chan error, 1)
	go func() { _, e := session.CallTool(ctx, &mcp.CallToolParams{Name:"list_task_lists", Arguments:map[string]any{}}); lateDone <- e }()
	select { case <-entered: case <-ctx.Done(): t.Fatal("late admission did not enter") }
	if err := manager.Disconnect(ctx); err != nil {
		t.Fatal(err)
	}
	close(release)
	select { case e := <-lateDone: if e == nil { t.Fatal("late admission accepted") }; case <-ctx.Done(): t.Fatal("late admission stalled") }
	mu.Lock()
	if encoded != lateBefore { t.Error("late admission encoded metadata") }
	mu.Unlock()
	if _, err := manager.AdmitAccess(ctx); err == nil {
		t.Fatal("disconnect admitted")
	}
	mu.Lock()
	before := encoded
	mu.Unlock()
	if _, err := call(); err == nil {
		t.Fatal("disconnect call admitted")
	}
	mu.Lock()
	if encoded != before {
		t.Error("disconnect reached transport")
	}
	mu.Unlock()
	_ = session.Close()
	_ = owned.Close()
	clean()
	_ = owned.Close()
}
