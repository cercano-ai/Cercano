package googleworkspace

// Opt-in synthetic cross-component test. No production assembly or keychain.
import (
	"context"
	"encoding/json"
	"fmt"
	"net/http"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"sync"
	"testing"
	"time"

	"cercano/source/server/internal/filelock"
	mcphost "cercano/source/server/internal/mcp_host"
	"github.com/modelcontextprotocol/go-sdk/mcp"
)

func TestInstalledSixteenBundle(t *testing.T) {
	python := os.Getenv("CERCANO_BUNDLE_TEST_HOST_PYTHON")
	if python == "" {
		t.Skip("opt-in installed private bundle")
	}
	fixture := os.Getenv("CERCANO_BUNDLE_TEST_BOOTSTRAP")
	for _, missing := range []bool{false, true} {
		name := "success-401-disconnect"
		if missing {
			name = "missing-scope"
		}
		// Four operations per owned generation leave room for barriers and
		// terminal cases in the unchanged per-session credential history.
		for batch := 0; batch < 4; batch++ {
			if batch > 0 && (missing || os.Getenv("CERCANO_BUNDLE_TEST_MODE") == "shell") {
				break
			}
			t.Run(fmt.Sprintf("%s-%d", name, batch), func(t *testing.T) { installedSixteenBundleCase(t, python, fixture, missing, batch) })
		}
	}
}

func installedSixteenBundleCase(t *testing.T, python, fixture string, missing bool, batch int) {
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
		t.Error("unexpected provider operation, including refresh (mock only)")
		return nil, ErrOAuth
	})
	data, err := os.ReadFile(os.Getenv("CERCANO_SIXTEEN_CASES"))
	if err != nil {
		t.Fatal(err)
	}
	var cases []struct {
		Tool   string         `json:"tool"`
		Args   map[string]any `json:"args"`
		Scopes []string       `json:"scopes"`
	}
	if err := json.Unmarshal(data, &cases); err != nil {
		t.Fatal(err)
	}
	if len(cases) != 16 {
		t.Fatal("case inventory")
	}
	scopes := map[string]bool{}
	for _, c := range cases {
		for _, scope := range c.Scopes {
			scopes[scope] = true
		}
	}
	for scope := range scopes {
		manager.config.Scopes = append(manager.config.Scopes, scope)
	}
	if missing {
		manager.config.Scopes = []string{"https://www.googleapis.com/auth/tasks.readonly"}
	}
	seed(t, manager, false)
	var mu sync.Mutex
	var binding *PrivateMetadataBinding

	var gate bool
	entered, release := make(chan struct{}), make(chan struct{})
	nonces := map[string]bool{}
	attempts, encoded := 0, 0
	cfg := mcphost.OwnedPrivateConfig{Root: root, Executable: python, Args: []string{"-I", "-B", fixture, os.Getenv("CERCANO_BUNDLE_TEST_ROOT"), os.Getenv("CERCANO_BUNDLE_TEST_ANCHOR"), fmt.Sprintf("%s-%t-%d", os.Getenv("CERCANO_BUNDLE_TEST_JOURNAL"), missing, batch), os.Getenv("CERCANO_BUNDLE_TEST_MODE"), root}}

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
			select {
			case <-release:
			case <-ctx.Done():
			}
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
	if missing {
		// Immutable policy requires its full grant at initialization. Do not
		// narrow policy or fabricate metadata to reach tool dispatch.
		if err == nil {
			_ = session.Close()
			t.Fatal("missing grants initialized")
		}
		_ = owned.Close()
		clean()
		t.Log("missing-grant MCP initialization rejected; per-tool missing-grant mode unsupported by immutable package")
		return
	}
	if err != nil {
		t.Fatal("actual MCP initialization failed", err)
	}
	defer session.Close()
	tools, err := session.ListTools(ctx, nil)
	if err != nil || len(tools.Tools) != 16 {
		t.Fatal("unexpected tool inventory", err)
	}
	invoke := func(name string, args map[string]any) (*mcp.CallToolResult, error) {
		mu.Lock()
		before := attempts
		mu.Unlock()
		result, err := session.CallTool(ctx, &mcp.CallToolParams{Name: name, Arguments: args})
		mu.Lock()
		after := attempts
		mu.Unlock()
		if after != before+1 {
			t.Fatal("automatic host replay")
		}
		return result, err
	}

	call := func() (*mcp.CallToolResult, error) { return invoke("list_task_lists", map[string]any{}) }
	text := func(r *mcp.CallToolResult) string {
		var out string
		for _, c := range r.Content {
			if c, ok := c.(*mcp.TextContent); ok {
				out += c.Text
			}
		}
		return out
	}
	// Exact anchored names, not count-only catalog acceptance.
	names := map[string]bool{}
	for _, tool := range tools.Tools {
		if names[tool.Name] {
			t.Fatal("duplicate catalog name", tool.Name)
		}
		names[tool.Name] = true
	}
	for _, c := range cases {
		name := c.Tool[strings.LastIndex(c.Tool, ".")+1:]
		if !names[name] {
			t.Fatal("missing catalog name", name)
		}
		delete(names, name)
	}
	if os.Getenv("CERCANO_BUNDLE_TEST_MODE") == "shell" {
		// The immutable app is stateless: it has no server session to
		// terminate with DELETE. Reap the owner first and verify that SDK
		// client close cannot reach admission through the fenced transport.
		if err := owned.Close(); err != nil {
			t.Fatal("shell owner close", err)
		}
		select {
		case <-owned.Done():
		default:
			t.Fatal("shell owner close did not reap the child")
		}
		mu.Lock()
		before := attempts
		mu.Unlock()
		_ = session.Close() // SDK attempts DELETE; no remote session exists.
		mu.Lock()
		after := attempts
		mu.Unlock()
		if after != before {
			t.Fatal("shell client close reached admission after owner close")
		}
		clean()
		t.Log("stateless shell launcher closed: child reaped and generation drained")
		return
	}
	var expected []string
	barrier := func(index int) {
		expected = append(expected, strconv.Itoa(index), "0")
		want := "- attempts-" + strings.Join(expected, ",") + " (ID: synthetic)"
		r, e := call()
		if e != nil || r == nil || r.IsError || !strings.Contains("\n"+text(r)+"\n", "\n"+want+"\n") {
			t.Fatalf("final HTTPS attempt journal %s: %v %v", want, e, r)
		}
		t.Log(want)
	}
	for i, c := range cases[batch*4 : batch*4+4] {
		r, e := invoke(c.Tool[strings.LastIndex(c.Tool, ".")+1:], c.Args)
		if e != nil || r == nil || r.IsError {
			t.Fatalf("literal case %s: %v %v", c.Tool, e, r)
		}
		barrier(batch*4 + i)
	}
	// Actual mutation: terminal 401 and ambiguous send, each followed by
	// an independent read barrier exposing ALL attempted final sends.
	if batch == 2 {
		for _, scenario := range []string{"401", "ambiguous reset"} {
			r, e := invoke("find_and_replace_doc", cases[8].Args)
			if e != nil || r == nil || !r.IsError {
				t.Fatal("mutation failure not terminal", scenario, e, r)
			}
			if scenario == "401" && text(r) != "Strict-mode credential unavailable." {
				t.Fatal("401 copy", text(r))
			}
			barrier(8)
		}
	}
	// A request already waiting in host admission must not cross disconnect.
	mu.Lock()
	gate = true
	lateBefore := encoded
	mu.Unlock()
	lateDone := make(chan error, 1)
	go func() {
		_, e := session.CallTool(ctx, &mcp.CallToolParams{Name: "list_task_lists", Arguments: map[string]any{}})
		lateDone <- e
	}()
	select {
	case <-entered:
	case <-ctx.Done():
		t.Fatal("late admission did not enter")
	}
	if err := manager.Disconnect(ctx); err != nil {
		t.Fatal(err)
	}
	close(release)
	select {
	case e := <-lateDone:
		if e == nil {
			t.Fatal("late admission accepted")
		}
	case <-ctx.Done():
		t.Fatal("late admission stalled")
	}
	mu.Lock()
	if encoded != lateBefore {
		t.Error("late admission encoded metadata")
	}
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
}
