//go:build darwin || linux

package server

import (
	"context"
	"crypto/sha256"
	"encoding/json"
	"fmt"
	"net/http"
	"os"
	"path/filepath"
	"slices"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/googleworkspace"
	"cercano/source/server/internal/hostsvc/credentials"
	"cercano/source/server/internal/mcp_host"
	"cercano/source/server/internal/secrets"
)

// This regression selects the pinned strict source ceiling but probes only two
// handles. Prior host tests cover permission and wire behavior for individual
// operations; the single-tool lifecycle test also covers child exit. Here the
// new assertion is generation-wide invalidation across unrelated operations.
func TestGoogleExpandedCatalogLifecycle(t *testing.T) {
	prepared := os.Getenv("CERCANO_EXPANDED_LIFECYCLE_PREPARED")
	if prepared == "" {
		t.Skip("requires an isolated pinned strict fixture (CERCANO_EXPANDED_LIFECYCLE_PREPARED)")
	}
	repo, err := filepath.Abs("../../../..")
	if err != nil {
		t.Fatal(err)
	}
	prepared, err = filepath.EvalSymlinks(prepared)
	if err != nil || !filepath.IsAbs(prepared) || filepath.Base(prepared) != "google-upstream-runtime" ||
		filepath.Base(filepath.Dir(prepared)) != "scratch" || filepath.Base(filepath.Dir(filepath.Dir(prepared))) == "scratch" {
		t.Fatal("expected an isolated <stage>/scratch/google-upstream-runtime")
	}
	for _, dir := range []string{prepared, filepath.Dir(prepared), filepath.Dir(filepath.Dir(prepared)), filepath.Join(prepared, "venv"), filepath.Join(prepared, "python"), filepath.Join(prepared, "strict-copy")} {
		if !requireOwnedPreparedEntry(t, dir).IsDir() {
			t.Fatalf("not a prepared directory: %s", dir)
		}
	}
	python := filepath.Join(prepared, "venv/bin/python")
	resolved, err := filepath.EvalSymlinks(python)
	if err != nil || !strings.HasPrefix(resolved, filepath.Join(prepared, "python")+string(os.PathSeparator)) {
		t.Fatal("interpreter does not resolve into the private Python tree")
	}
	requireOwnedPreparedEntry(t, resolved)

	ledger, err := os.ReadFile(filepath.Join(repo, "verification/google-workspace-policy/support-ledger.json"))
	if err != nil || fmt.Sprintf("%x", sha256.Sum256(ledger)) != "4eb67787708f98b165cde459d6f2b371513e5c7ff2b641a8ff3dc07e5313835c" {
		t.Fatal("expected the pinned 24-tool support ledger")
	}
	var catalog struct {
		Tools []struct {
			ID          string   `json:"tool_id"`
			Disposition string   `json:"disposition"`
			Scopes      []string `json:"scopes"`
		} `json:"tools"`
	}
	if err := json.Unmarshal(ledger, &catalog); err != nil {
		t.Fatal(err)
	}
	toolScopes := map[string][]string{}
	scopes := []string{"openid", "email"}
	var wantNames []string
	for _, tool := range catalog.Tools {
		if tool.Disposition != "implemented-offline-only" {
			continue
		}
		_, id, _ := strings.Cut(tool.ID, ".")
		_, id, _ = strings.Cut(id, ".")
		if id == "" || len(tool.Scopes) == 0 || toolScopes[id] != nil {
			t.Fatalf("invalid selected tool: %s", tool.ID)
		}
		toolScopes[id] = tool.Scopes
		wantNames = append(wantNames, mcphost.ToolName("google-private", id))
		for _, scope := range tool.Scopes {
			if !slices.Contains(scopes, scope) {
				scopes = append(scopes, scope)
			}
		}
	}
	if len(wantNames) != 24 {
		t.Fatal("expected exactly 24 selected tools")
	}
	slices.Sort(wantNames)

	base, err := filepath.EvalSymlinks(os.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	root, err := os.MkdirTemp(base, "gl")
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() {
		if err := os.RemoveAll(root); err != nil {
			t.Error(err)
		}
	})
	const account = "google-workspace:rpc-test"
	backend := &acceptanceBackend{records: map[string]string{account: `{"version":1,"revision":"` + strings.Repeat("0", 64) + `","state":"logged-out"}`}}
	store, err := credentials.NewCoordinatedStore(backend, t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	journal := func(name string) string {
		t.Helper()
		path := filepath.Join(t.TempDir(), name)
		if err := os.WriteFile(path, nil, 0600); err != nil {
			t.Fatal(err)
		}
		return path
	}
	events, attempts, admitted := journal("events"), journal("attempts"), journal("admitted")
	reg := agenttools.NewRegistry()
	runtime := &googleworkspace.PrivateToolRuntime{Root: root, Executable: python, Registry: reg, ToolScopes: toolScopes,
		Args: []string{"-I", "-B", filepath.Join(repo, "verification/google-workspace-private/expanded_lifecycle_fixture.py"), prepared, events, attempts, admitted}}
	body, err := json.Marshal(map[string]any{"access_token": "ACCESS_SENTINEL", "refresh_token": "REFRESH_SENTINEL", "token_type": "Bearer", "expires_in": 3600, "scope": strings.Join(scopes, " ")})
	if err != nil {
		t.Fatal(err)
	}
	var refreshes atomic.Int32
	s, c := googleAcceptanceScopedRPCFixture(t, fakeGoogleBrowser, string(body), scopes, func(d *googleworkspace.LifecycleDependencies) {
		d.OpenStore = func(context.Context, string, secrets.Options) (secrets.Store, error) { return store, nil }
		d.PrivateTools = runtime
		issuer := d.Client.Transport
		d.Client.Transport = googleTransport(func(r *http.Request) (*http.Response, error) {
			if r.Method == "POST" && r.URL.String() == "https://oauth2.googleapis.com/token" {
				if err := r.ParseForm(); err != nil {
					return nil, err
				}
				if r.Form.Get("grant_type") == "refresh_token" {
					refreshes.Add(1)
				}
			}
			return issuer.RoundTrip(r)
		})
	})
	ctx, cancel := context.WithTimeout(context.Background(), 60*time.Second)
	defer cancel()
	lifecycle := s.GoogleLifecycle()
	connect := func() {
		t.Helper()
		ch, err := c.ConnectGoogle(ctx)
		if err != nil {
			t.Fatal(err)
		}
		var connected bool
		for event := range ch {
			if event.Err != nil {
				t.Fatal("synthetic connect failed")
			}
			connected = event.Status != nil && event.Status.State == "connected"
		}
		if !connected || len(reg.All()) != 0 {
			t.Fatal("expected connected credential without automatic catalog activation")
		}
	}
	writeName := mcphost.ToolName("google-private", "manage_task")
	readName := mcphost.ToolName("google-private", "list_calendars")
	writeArgs := json.RawMessage(`{"action":"create","task_list_id":"offline_List-123","title":"Synthetic task item"}`)
	readArgs := json.RawMessage(`{}`)
	start := func() (agenttools.Tool, agenttools.Tool) {
		t.Helper()
		if err := lifecycle.StartPrivateTools(ctx); err != nil {
			t.Fatalf("start pinned catalog: %v", err)
		}
		var got []string
		for _, tool := range reg.All() {
			got = append(got, tool.Name())
		}
		slices.Sort(got)
		if !slices.Equal(got, wantNames) {
			t.Fatalf("unexpected private inventory: %v", got)
		}
		w, _ := reg.Get(writeName)
		r, _ := reg.Get(readName)
		if w == nil || r == nil {
			t.Fatal("missing probe handles")
		}
		return w, r
	}
	call := func(tool agenttools.Tool, args json.RawMessage, stale bool) {
		t.Helper()
		result, err := tool.Execute(ctx, args)
		if ctx.Err() != nil || (stale && (err == nil || result != nil)) || (!stale && (err != nil || result == nil)) {
			t.Fatalf("unexpected %s result (stale=%t): %v", tool.Name(), stale, err)
		}
	}
	admittedSnapshot := func() string {
		t.Helper()
		b, err := os.ReadFile(admitted)
		if err != nil {
			t.Fatal(err)
		}
		if len(b) == 0 || strings.ReplaceAll(string(b), "{\"event\": \"admitted_http\"}\n", "") != "" {
			t.Fatal("missing or invalid admitted HTTP evidence")
		}
		return string(b)
	}
	unchanged := func(before string) {
		t.Helper()
		if admittedSnapshot() != before {
			t.Fatal("stale handle reached the private MCP application")
		}
	}
	var wantEvents, wantAttempts []map[string]any
	calendar := map[string]any{"tool": "gcalendar.calendar_tools.list_calendars", "method": "GET", "origin": "https://www.googleapis.com", "path": "/calendar/v3/users/me/calendarList", "query": map[string]any{"alt": "json"}, "body": nil}
	assertJournals := func() {
		t.Helper()
		assertGoogleResourceJournal(t, attempts, "attempts", wantAttempts)
		assertGoogleResourceJournal(t, events, "validated actions", wantEvents)
	}
	recordEvent := func(event map[string]any) {
		t.Helper()
		wantEvents = append(wantEvents, event)
		wantAttempts = append(wantAttempts, map[string]any{"event": "resource_attempt"})
		assertJournals()
	}

	connect()
	write, read := start()
	assertJournals()
	call(write, writeArgs, false)
	recordEvent(map[string]any{"tool": "gtasks.tasks_tools.manage_task", "method": "POST", "origin": "https://tasks.googleapis.com", "path": "/tasks/v1/lists/offline_List-123/tasks", "query": map[string]any{"alt": "json"}, "body": map[string]any{"title": "Synthetic task item"}})
	call(read, readArgs, false)
	recordEvent(calendar)
	before := admittedSnapshot()
	previous, err := store.CredentialSnapshot(ctx, account)
	if err != nil {
		t.Fatal(err)
	}
	// Keep the bound revision and all OAuth fields except the expiry. The next
	// write attempt must exercise the real transport-admission refresh path.
	raw, err := backend.Read(account)
	var record struct {
		Version  int    `json:"version"`
		Revision string `json:"revision"`
		State    string `json:"state"`
		Payload  string `json:"payload,omitempty"`
	}
	var payload map[string]any
	if err != nil || json.Unmarshal([]byte(raw), &record) != nil || json.Unmarshal([]byte(previous.Payload), &payload) != nil {
		t.Fatal("cannot expire synthetic credential")
	}
	payload["expires_at"] = "2000-01-01T00:00:00Z"
	expired, _ := json.Marshal(payload)
	record.Payload = string(expired)
	updated, _ := json.Marshal(record)
	if err := backend.Replace(account, string(updated)); err != nil {
		t.Fatal(err)
	}
	call(write, writeArgs, true)
	rotated, err := store.CredentialSnapshot(ctx, account)
	if err != nil || previous.Revision == rotated.Revision || refreshes.Load() != 1 ||
		!strings.Contains(rotated.Payload, "ACCESS_ROTATED") || !strings.Contains(rotated.Payload, "REFRESH_ROTATED") {
		t.Fatalf("transport admission did not rotate credentials exactly once (refreshes=%d, revision changed=%t, snapshot error=%t)", refreshes.Load(), previous.Revision != rotated.Revision, err != nil)
	}
	if store.AdmitAttempt(ctx, account, previous.Revision) == nil {
		t.Fatal("old revision still admitted")
	}
	call(read, readArgs, true)
	call(write, writeArgs, true)
	unchanged(before)
	assertJournals()
	deadline := time.NewTimer(5 * time.Second)
	defer deadline.Stop()
	poll := time.NewTicker(10 * time.Millisecond)
	defer poll.Stop()
	for len(reg.All()) != 0 {
		select {
		case <-deadline.C:
			t.Fatal("invalidated catalog did not unregister")
		case <-poll.C:
		}
	}
	if lifecycle.PrivateToolsState() != "unavailable" {
		t.Fatal("invalidated catalog automatically became available")
	}

	connect()
	newWrite, newRead := start()
	if newWrite == write || newRead == read {
		t.Fatal("explicit restart reused retained handles")
	}
	before = admittedSnapshot()
	call(write, writeArgs, true)
	call(read, readArgs, true)
	unchanged(before)
	assertJournals()
	call(newRead, readArgs, false)
	recordEvent(calendar)

	before = admittedSnapshot()
	if status, err := c.DisconnectGoogle(ctx); err != nil || !status.GetLocalRemoved() {
		t.Fatalf("disconnect did not remove local credential: %v", err)
	}
	if len(reg.All()) != 0 || lifecycle.PrivateToolsState() != "unavailable" {
		t.Fatal("disconnect left private catalog available")
	}
	call(newWrite, writeArgs, true)
	call(newRead, readArgs, true)
	unchanged(before)
	assertJournals()
	if refreshes.Load() != 1 {
		t.Fatal("stale call caused an additional refresh")
	}
}
