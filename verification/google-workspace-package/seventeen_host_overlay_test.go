package googleworkspace

// Opt-in synthetic cross-component test. No production assembly or keychain.
import (
	"context"
	"encoding/json"
	"fmt"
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

func TestInstalledSeventeenBundle(t *testing.T) {
	python := os.Getenv("CERCANO_BUNDLE_TEST_HOST_PYTHON")
	if python == "" {
		t.Skip("opt-in installed private bundle")
	}
	for _, name := range []string{"full-grants", "without-drive-file"} {
		t.Run(name, func(t *testing.T) { installedSeventeenBundleCase(t, python, name != "full-grants") })
	}
}

func installedSeventeenBundleCase(t *testing.T, python string, missing bool) {
	fixture := os.Getenv("CERCANO_BUNDLE_TEST_BOOTSTRAP")
	mode := os.Getenv("CERCANO_BUNDLE_TEST_MODE")
	if mode != "shell" && mode != "direct" {
		t.Fatal("invalid mode")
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
		t.Error("unexpected provider operation, including refresh (mock only)")
		return nil, ErrOAuth
	})
	data, err := os.ReadFile(os.Getenv("CERCANO_BUNDLE_TEST_BASE_CASES"))
	if err != nil {
		t.Fatal(err)
	}
	var cases []struct {
		Tool   string   `json:"tool"`
		Scopes []string `json:"scopes"`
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
	const driveFile = "https://www.googleapis.com/auth/drive.file"
	scopes[driveFile] = true
	for scope := range scopes {
		if !missing || scope != driveFile {
			manager.config.Scopes = append(manager.config.Scopes, scope)
		}
	}
	seed(t, manager, false)
	var mu sync.Mutex
	var binding *PrivateMetadataBinding

	nonces := map[string]bool{}
	attempts := 0
	cfg := mcphost.OwnedPrivateConfig{Root: root, Executable: python, Args: []string{"-I", "-B", fixture, os.Getenv("CERCANO_BUNDLE_TEST_ROOT"), os.Getenv("CERCANO_BUNDLE_TEST_ANCHOR"), fmt.Sprintf("%s-%t", os.Getenv("CERCANO_BUNDLE_TEST_JOURNAL"), missing), mode, root}}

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
			binding, e = NewPrivateMetadataBinding("test", a.Generation, snapshot)
			if e != nil {
				return mcphost.PrivateAdmission{}, e
			}
		}
		return binding.Encode(snapshot, a, time.Now())
	}
	// Current public owned API is StartOwnedPrivateHTTP (no LaunchOwnedPrivateHTTP exists).
	owned, err := mcphost.StartOwnedPrivateHTTP(ctx, cfg)
	if err != nil {
		t.Fatal("private startup failed", err)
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
		if !strings.Contains(err.Error(), "mcp: authenticated HTTP request failed") {
			t.Fatal("expected admission denial on initialize", err)
		}
		if err := owned.Close(); err != nil {
			t.Fatal(err)
		}
		select {
		case <-owned.Done():
		default:
			t.Fatal("owner close did not reap child")
		}
		clean()
		t.Log("missing-grant MCP initialization rejected; per-tool missing-grant mode unsupported by immutable package")
		return
	}
	if err != nil {
		t.Fatal("actual MCP initialization failed", err)
	}
	defer session.Close()
	tools, err := session.ListTools(ctx, nil)
	if err != nil || tools.NextCursor != "" || len(tools.Tools) != 17 {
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
	const driveTool = "update_drive_file"
	if !names[driveTool] {
		t.Fatal("missing Drive metadata tool")
	}
	delete(names, driveTool)
	if len(names) != 0 {
		t.Fatal("unexpected names", names)
	}
	args := map[string]any{"file_id": "offline-shortcut", "name": "New name", "description": ""}
	if mode == "direct" {
		// One independent Tasks read after each case returns the cumulative
		// final-connection attempt journal, even if a tool suppresses an error.
		for i, tc := range []struct {
			journal string
			ok      bool
		}{
			{"GET,PATCH,barrier", true},
			{"GET,PATCH,barrier,GET-401,barrier", false},
			{"GET,PATCH,barrier,GET-401,barrier,GET,PATCH-reset,barrier", false},
		} {
			r, e := invoke(driveTool, args)
			if e != nil || r == nil || r.IsError == tc.ok {
				t.Fatalf("Drive case %d: %v %v", i, e, r)
			}
			if tc.ok && (!strings.Contains(text(r), "Successfully updated file: New name") || !strings.Contains(text(r), "File ID: offline-shortcut")) {
				t.Fatal("unexpected success result", text(r))
			}
			if i == 1 && text(r) != "Strict-mode credential unavailable." {
				t.Fatal("unexpected 401 result", text(r))
			}
			b, e := call()
			want := "- attempts-" + tc.journal + " (ID: synthetic)"
			if e != nil || b == nil || b.IsError || !strings.Contains("\n"+text(b)+"\n", "\n"+want+"\n") {
				t.Fatalf("case %d attempt journal: want %s, got %v %v", i, want, e, b)
			}
			t.Log(want)
		}
	} else {
		t.Log("shell launch: exact 17-tool catalog; no tool dispatch")
	}
	if err := owned.Close(); err != nil {
		t.Fatal(err)
	}
	select {
	case <-owned.Done():
	default:
		t.Fatal("owner close did not reap child")
	}
	mu.Lock()
	before := attempts
	mu.Unlock()
	if _, err := session.CallTool(ctx, &mcp.CallToolParams{Name: driveTool, Arguments: args}); err == nil {
		t.Fatal("closed generation accepted a call")
	}
	_ = session.Close()
	mu.Lock()
	after := attempts
	mu.Unlock()
	if after != before {
		t.Fatal("closed generation reached admission")
	}
	clean()
	t.Log("owner reaped, generation drained, late call/client close fenced")
}
