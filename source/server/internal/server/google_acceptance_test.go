//go:build darwin || linux

package server

import (
	"bytes"
	"context"
	"encoding/json"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/url"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"sync/atomic"
	"syscall"
	"testing"
	"time"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/googleworkspace"
	"cercano/source/server/internal/hostsvc/credentials"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/secrets"
	"cercano/source/server/pkg/agentclient"
	"cercano/source/server/pkg/config"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc"
)

type acceptanceBackend struct {
	mu      sync.Mutex
	records map[string]string
}

func (b *acceptanceBackend) Read(k string) (string, error) {
	b.mu.Lock()
	defer b.mu.Unlock()
	v, ok := b.records[k]
	if !ok {
		return "", fmt.Errorf("missing isolated record")
	}
	return v, nil
}
func (b *acceptanceBackend) Replace(k, v string) error {
	b.mu.Lock()
	defer b.mu.Unlock()
	b.records[k] = v
	return nil
}
func (b *acceptanceBackend) Keys() ([]string, error) {
	b.mu.Lock()
	defer b.mu.Unlock()
	var keys []string
	for k := range b.records {
		keys = append(keys, k)
	}
	return keys, nil
}

type acceptanceProvider struct {
	calls         int
	observedFirst bool
	observedError bool
}

func (*acceptanceProvider) Name() string { return "offline-script" }
func (*acceptanceProvider) Capabilities() inference.Capabilities {
	return inference.Capabilities{SupportsTools: true}
}
func (*acceptanceProvider) Chat(context.Context, llm.ChatRequest) (llm.ChatResponse, error) {
	return llm.ChatResponse{}, fmt.Errorf("stream required")
}
func (p *acceptanceProvider) StreamChat(_ context.Context, req llm.ChatRequest) (llm.StreamReader, error) {
	raw, _ := json.Marshal(req)
	p.observedFirst = p.observedFirst || bytes.Contains(raw, []byte("offline-call-1"))
	p.observedError = p.observedError || bytes.Contains(raw, []byte(`"is_error":true`))
	p.calls++
	events := []llm.StreamEvent{{Type: llm.EventMessageStart}}
	if p.calls == 1 {
		events = append(events, llm.StreamEvent{Type: llm.EventToolUseStart, ToolUseID: "synthetic-call", ToolName: "mcp__google-private__list_task_lists"}, llm.StreamEvent{Type: llm.EventToolUseInputDelta, TextDelta: `{}`}, llm.StreamEvent{Type: llm.EventToolUseStop})
	} else {
		events = append(events, llm.StreamEvent{Type: llm.EventTextDelta, TextDelta: "done"})
	}
	events = append(events, llm.StreamEvent{Type: llm.EventMessageStop, StopReason: "end_turn"})
	return &acceptanceStream{events: events}, nil
}

type acceptanceStream struct{ events []llm.StreamEvent }

func (s *acceptanceStream) Next() (llm.StreamEvent, bool, error) {
	if len(s.events) == 0 {
		return llm.StreamEvent{}, false, nil
	}
	e := s.events[0]
	s.events = s.events[1:]
	return e, true, nil
}
func (*acceptanceStream) Close() error { return nil }

func TestGoogleClientAcceptance(t *testing.T) {
	python := os.Getenv("CERCANO_PRIVATE_UPSTREAM_PYTHON")
	if python == "" {
		t.Skip("requires prepared offline venv")
	}
	if !filepath.IsAbs(python) {
		t.Fatal("absolute venv required")
	}
	if _, err := os.Stat(filepath.Join(filepath.Dir(filepath.Dir(python)), "pyvenv.cfg")); err != nil {
		t.Fatal(err)
	}
	repo, err := filepath.Abs("../../../..")
	if err != nil {
		t.Fatal(err)
	}
	for _, name := range []string{"private_admission.py", "private_launcher.py", "upstream_strict.py", "workspace_app.py"} {
		prepared, e := os.ReadFile(filepath.Join(repo, "scratch/google-upstream-runtime/strict-copy/cercano_google_strict", name))
		if e != nil {
			t.Fatal(e)
		}
		current, e := os.ReadFile(filepath.Join(repo, "source/server/integrations/google_workspace", name))
		if e != nil || !bytes.Equal(prepared, current) {
			t.Fatalf("stale prepared artifact %s", name)
		}
	}
	base, err := filepath.EvalSymlinks(os.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	root, err := os.MkdirTemp(base, "gca-")
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() {
		entries, e := os.ReadDir(root)
		if e != nil {
			t.Error(e)
			return
		}
		for _, v := range entries {
			if v.Name() != "transport.lock" {
				t.Errorf("undrained generation: %s", v.Name())
			}
		}
		os.Remove(filepath.Join(root, "transport.lock"))
		if e := os.Remove(root); e != nil {
			t.Error(e)
		}
	})
	backend := &acceptanceBackend{records: map[string]string{"google-workspace:rpc-test": `{"version":1,"revision":"` + strings.Repeat("0", 64) + `","state":"logged-out"}`}}
	coordinationRoot := t.TempDir()
	store, err := credentials.NewCoordinatedStore(backend, coordinationRoot)
	if err != nil {
		t.Fatal(err)
	}
	evidence := filepath.Join(t.TempDir(), "resource-events")
	if err := os.WriteFile(evidence, nil, 0600); err != nil {
		t.Fatal(err)
	}
	assertResources := func(want string) {
		t.Helper()
		got, err := os.ReadFile(evidence)
		if err != nil || string(got) != want {
			t.Fatalf("resource transitions: %q err=%v", got, err)
		}
	}
	var refreshes atomic.Int32
	reg := agenttools.NewRegistry()
	runtime := &googleworkspace.PrivateToolRuntime{Root: root, Executable: python, Args: []string{"-I", "-B", filepath.Join(repo, "verification/google-workspace-private/acceptance_fixture.py"), "--events", evidence}, Registry: reg, ToolScopes: map[string][]string{"list_task_lists": {"https://www.googleapis.com/auth/tasks.readonly"}}}
	const tokenBody = `{"access_token":"ACCESS_SENTINEL","refresh_token":"REFRESH_SENTINEL","token_type":"Bearer","expires_in":3600,"scope":"openid email https://www.googleapis.com/auth/tasks.readonly"}`
	s, c := googleAcceptanceRPCFixture(t, fakeGoogleBrowser, tokenBody, func(d *googleworkspace.LifecycleDependencies) {
		d.OpenStore = func(context.Context, string, secrets.Options) (secrets.Store, error) { return store, nil }
		d.PrivateTools = runtime
		transport := d.Client.Transport
		d.Client.Transport = googleTransport(func(r *http.Request) (*http.Response, error) {
			if r.URL.String() == "https://oauth2.googleapis.com/token" {
				if err := r.ParseForm(); err != nil {
					return nil, err
				}
				if r.Form.Get("grant_type") == "refresh_token" {
					refreshes.Add(1)
				}
			}
			return transport.RoundTrip(r)
		})
	})
	ctx, cancel := context.WithTimeout(context.Background(), 45*time.Second)
	defer cancel()
	ch, err := c.ConnectGoogle(ctx)
	if err != nil {
		t.Fatal(err)
	}
	var last *proto.GoogleAccountStatus
	for event := range ch {
		if event.Err != nil {
			t.Fatal(event.Err)
		}
		last = event.Status
	}
	if last == nil || last.State != "connected" {
		t.Fatalf("connect: %v", last)
	}
	if len(reg.All()) != 0 || s.GoogleLifecycle().PrivateToolsState() == "ready" {
		t.Fatal("automatic activation")
	}
	// Each rendezvous is inside the actual tools/list response path. Cancellation
	// is drained before release; this does NOT assert atomic post-list publication.
	originalArgs := append([]string(nil), runtime.Args...)
	for _, mode := range []string{"cancel", "close", "disconnect", "exit", "release"} {
		gate := filepath.Join(t.TempDir(), "list.fifo")
		if err := syscall.Mkfifo(gate, 0600); err != nil {
			t.Fatal(err)
		}
		runtime.Args = append(append([]string(nil), originalArgs...), "list-barrier", gate)
		s.GoogleLifecycle().Close()
		s, c = googleAcceptanceRPCFixture(t, fakeGoogleBrowser, tokenBody, func(d *googleworkspace.LifecycleDependencies) {
			d.OpenStore = func(context.Context, string, secrets.Options) (secrets.Store, error) { return store, nil }
			d.PrivateTools = runtime
			transport := d.Client.Transport
			d.Client.Transport = googleTransport(func(r *http.Request) (*http.Response, error) {
				if r.URL.String() == "https://oauth2.googleapis.com/token" {
					if err := r.ParseForm(); err != nil {
						return nil, err
					}
					if r.Form.Get("grant_type") == "refresh_token" {
						refreshes.Add(1)
					}
				}
				return transport.RoundTrip(r)
			})
		})
		operation, stop := context.WithCancel(ctx)
		finished := make(chan error, 1)
		done := make(chan struct{})
		owner := s.GoogleLifecycle()
		go func() { defer close(done); finished <- owner.StartPrivateTools(operation) }()
		t.Cleanup(func() {
			stop()
			select {
			case <-done:
			case <-time.After(5 * time.Second):
				t.Error("start did not drain")
			}
		})
		writer, err := acceptanceFIFO(operation, gate, finished)
		if err != nil {
			stop()
			t.Fatal(mode, err)
		}
		t.Cleanup(func() { writer.Close() })
		if len(reg.All()) != 0 {
			t.Fatal("catalog before list response")
		}

		switch mode {
		case "cancel":
			stop()
		case "close":
			// Closing the RPC client alone does not own this explicit host-side
			// start. Close both client and lifecycle, as host shutdown does.
			c.Close()
			s.GoogleLifecycle().Close()
		case "disconnect":
			if st, err := c.DisconnectGoogle(ctx); err != nil || !st.LocalRemoved {
				t.Fatal(st, err)
			}
		case "exit":
			if _, err := writer.Write([]byte("X")); err != nil {
				t.Fatal(err)
			}
		case "release":
			if _, err := writer.Write([]byte("R")); err != nil {
				t.Fatal(err)
			}
		}
		select {
		case err := <-finished:
			if (mode == "release") != (err == nil) {
				t.Fatalf("%s: %v", mode, err)
			}
		case <-ctx.Done():
			t.Fatal(ctx.Err())
		}
		writer.Close()
		stop()
		if mode != "release" {
			if len(reg.All()) != 0 || s.GoogleLifecycle().PrivateToolsState() == "ready" {
				t.Fatal("failed generation published")
			}
			entries, err := os.ReadDir(root)
			if err != nil {
				t.Fatal(err)
			}
			for _, entry := range entries {
				if entry.Name() != "transport.lock" {
					t.Fatalf("%s leaked %s", mode, entry.Name())
				}
			}
		}
		if mode == "disconnect" {
			events, err := c.ConnectGoogle(ctx)
			if err != nil {
				t.Fatal(err)
			}
			for event := range events {
				if event.Err != nil {
					t.Fatal(event.Err)
				}
			}
		}
	}
	runtime.Args = originalArgs
	if len(reg.All()) != 1 {
		t.Fatal("unexpected catalog")
	}
	for _, allow := range []bool{false, true} {
		prompts := 0
		provider := &acceptanceProvider{}
		_, err := agent.RunToolLoop(ctx, agent.ToolLoopInput{Provider: provider, Registry: reg, Permissions: agent.NewStaticPermissionStore(agent.ModeStrict), UserInput: "list synthetic task lists", PermissionRequester: func(context.Context, string, string, json.RawMessage, llm.Permission, bool) (bool, error) {
			prompts++
			return allow, nil
		}})
		if err != nil || prompts != 1 {
			t.Fatalf("gate: prompts=%d err=%v", prompts, err)
		}
		if !allow {
			assertResources("")
		}
		if allow && !provider.observedFirst {
			t.Fatal("approved call did not return first synthetic resource response")
		}
	}
	stale := agenttools.NewRegistry()
	stale.MustRegister(reg.All()[0])
	// Synthetic backend expiry seam: preserve the coordinated revision and all
	// OAuth fields, changing only expiry so admission must perform real refresh.
	beforeRefresh, err := store.CredentialSnapshot(ctx, "google-workspace:rpc-test")
	if err != nil {
		t.Fatal(err)
	}
	raw, err := backend.Read("google-workspace:rpc-test")
	if err != nil {
		t.Fatal(err)
	}
	var record struct {
		Version  int    `json:"version"`
		Revision string `json:"revision"`
		State    string `json:"state"`
		Payload  string `json:"payload,omitempty"`
	}
	if err := json.Unmarshal([]byte(raw), &record); err != nil {
		t.Fatal(err)
	}
	var payload map[string]any
	if err := json.Unmarshal([]byte(beforeRefresh.Payload), &payload); err != nil {
		t.Fatal(err)
	}
	payload["expires_at"] = "2000-01-01T00:00:00Z"
	expired, _ := json.Marshal(payload)
	record.Payload = string(expired)
	updated, _ := json.Marshal(record)
	if err := backend.Replace("google-workspace:rpc-test", string(updated)); err != nil {
		t.Fatal(err)
	}
	assertResources("ACCESS_SENTINEL\n")
	// Real transport admission refreshes, but may not rebind the ready child.
	acceptanceTool(t, ctx, stale, true)
	afterRefresh, err := store.CredentialSnapshot(ctx, "google-workspace:rpc-test")
	if err != nil || refreshes.Load() != 1 || afterRefresh.Revision == beforeRefresh.Revision ||
		!strings.Contains(afterRefresh.Payload, "ACCESS_ROTATED") || !strings.Contains(afterRefresh.Payload, "REFRESH_ROTATED") {
		t.Fatalf("active refresh did not rotate snapshot: %v", err)
	}
	if err := store.AdmitAttempt(ctx, "google-workspace:rpc-test", beforeRefresh.Revision); err == nil {
		t.Fatal("old binding admitted")
	}
	acceptanceTool(t, ctx, stale, true)
	exitGate := filepath.Join(t.TempDir(), "exit.fifo")
	if err := syscall.Mkfifo(exitGate, 0600); err != nil {
		t.Fatal(err)
	}
	assertResources("ACCESS_SENTINEL\n")
	runtime.Args = append(runtime.Args, "rotated", "ready-exit", exitGate)
	// Restart retains only the record backend/coordination root, never a grant seed.
	revision, err := store.CredentialRevision(ctx, "google-workspace:rpc-test")
	if err != nil {
		t.Fatal(err)
	}
	oldLifecycle := s.GoogleLifecycle()
	oldLifecycle.Close()
	if len(reg.All()) != 0 {
		t.Fatal("restart retained catalog")
	}
	restarted, err := credentials.NewCoordinatedStore(backend, coordinationRoot)
	if err != nil {
		t.Fatal(err)
	}
	s, c = googleAcceptanceRPCFixture(t, fakeGoogleBrowser, tokenBody, func(d *googleworkspace.LifecycleDependencies) {
		d.OpenStore = func(context.Context, string, secrets.Options) (secrets.Store, error) { return restarted, nil }
		d.PrivateTools = runtime
		transport := d.Client.Transport
		d.Client.Transport = googleTransport(func(r *http.Request) (*http.Response, error) {
			if r.URL.String() == "https://oauth2.googleapis.com/token" {
				if err := r.ParseForm(); err != nil {
					return nil, err
				}
				if r.Form.Get("grant_type") == "refresh_token" {
					refreshes.Add(1)
				}
			}
			return transport.RoundTrip(r)
		})
	})
	status, err := c.GoogleStatus(ctx)
	if err != nil || !status.CredentialConnected || status.UpstreamState == "ready" {
		t.Fatal("restart status", status, err)
	}
	if err := s.GoogleLifecycle().StartPrivateTools(ctx); err != nil {
		t.Fatal(err)
	}
	oldLifecycle.Close() // Repeated old-owner cleanup must not remove B.
	// A is drained; its cached handle must fail through the strict agent path.
	for _, check := range []struct {
		registry *agenttools.Registry
		stale    bool
	}{{stale, true}, {reg, false}} {
		provider := &acceptanceProvider{}
		_, err := agent.RunToolLoop(ctx, agent.ToolLoopInput{Provider: provider, Registry: check.registry, Permissions: agent.NewStaticPermissionStore(agent.ModeStrict), UserInput: "list synthetic task lists", PermissionRequester: func(context.Context, string, string, json.RawMessage, llm.Permission, bool) (bool, error) {
			return true, nil
		}})
		if err != nil || provider.observedError != check.stale || provider.observedFirst == check.stale {
			t.Fatalf("replacement/stale gate: stale=%v error=%v first=%v err=%v", check.stale, provider.observedError, provider.observedFirst, err)
		}
	}
	if len(reg.All()) != 1 {
		t.Fatal("old cleanup unregistered replacement")
	}
	if refreshes.Load() != 1 {
		t.Fatal("issuer refresh replayed")
	}
	assertResources("ACCESS_SENTINEL\nACCESS_ROTATED\n")
	// Command is sent only after ready B has completed its actual resource call.
	readyStale := agenttools.NewRegistry()
	readyStale.MustRegister(reg.All()[0])
	exitWriter, err := acceptanceFIFO(ctx, exitGate, nil)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { exitWriter.Close() })
	if _, err := exitWriter.Write([]byte("X")); err != nil {
		t.Fatal(err)
	}
	exitWriter.Close()
	// Observe lifecycle completion, not an assumed child scheduling delay.
	tick := time.NewTicker(time.Millisecond)
	defer tick.Stop()
	for s.GoogleLifecycle().PrivateToolsState() == "ready" || len(reg.All()) != 0 {
		select {
		case <-ctx.Done():
			t.Fatal(ctx.Err())
		case <-tick.C:
		}
	}
	status, err = c.GoogleStatus(ctx)
	if err != nil || status.UpstreamState != "unavailable" {
		t.Fatalf("ready exit: %v %v", status, err)
	}
	acceptanceTool(t, ctx, readyStale, true)
	for i := 0; i < 3; i++ {
		status, err = c.GoogleStatus(ctx)
		if err != nil || status.UpstreamState != "unavailable" || len(reg.All()) != 0 {
			t.Fatal("automatic restart", status, err)
		}
	}
	// Explicitly start a fresh ready generation so reconnect invalidation is
	// exercised independently of the already-dead child's handles.
	if err := s.GoogleLifecycle().StartPrivateTools(ctx); err != nil {
		t.Fatal(err)
	}
	if len(reg.All()) != 1 {
		t.Fatal("explicit post-exit restart not ready")
	}
	reconnectStale := agenttools.NewRegistry()
	reconnectStale.MustRegister(reg.All()[0])
	reconnect, err := c.ConnectGoogle(ctx)
	if err != nil {
		t.Fatal(err)
	}
	for event := range reconnect {
		if event.Err != nil {
			t.Fatal(event.Err)
		}
		last = event.Status
	}
	if last == nil || last.State != "connected" || len(reg.All()) != 0 {
		t.Fatal("reconnect did not invalidate catalog", last)
	}
	if err := store.AdmitAttempt(ctx, "google-workspace:rpc-test", revision); err == nil {
		t.Fatal("old revision admitted after reconnect")
	}

	acceptanceTool(t, ctx, reconnectStale, true)
	// Disconnect must invalidate a CURRENT, working ready handle, independently
	// of the reconnect-stale handle above. The reconnect issued sentinel tokens.
	// Lifecycle dependencies snapshot runtime arguments at construction, so use
	// a new owner with the sentinel fixture configuration, not B's rotated one.
	s.GoogleLifecycle().Close()
	runtime.Args = originalArgs
	s, c = googleAcceptanceRPCFixture(t, fakeGoogleBrowser, tokenBody, func(d *googleworkspace.LifecycleDependencies) {
		d.OpenStore = func(context.Context, string, secrets.Options) (secrets.Store, error) { return restarted, nil }
		d.PrivateTools = runtime
		transport := d.Client.Transport
		d.Client.Transport = googleTransport(func(r *http.Request) (*http.Response, error) {
			if r.URL.String() == "https://oauth2.googleapis.com/token" {
				if err := r.ParseForm(); err != nil {
					return nil, err
				}
				if r.Form.Get("grant_type") == "refresh_token" {
					refreshes.Add(1)
				}
			}
			return transport.RoundTrip(r)
		})
	})
	if err := s.GoogleLifecycle().StartPrivateTools(ctx); err != nil {
		t.Fatal(err)
	}
	status, err = c.GoogleStatus(ctx)
	if err != nil || !status.CredentialConnected || status.UpstreamState != "ready" || len(reg.All()) != 1 {
		t.Fatalf("fresh disconnect generation not ready: %v %v", status, err)
	}
	disconnectHandle := agenttools.NewRegistry()
	disconnectHandle.MustRegister(reg.All()[0])
	acceptanceTool(t, ctx, disconnectHandle, false)
	const disconnectJournal = "ACCESS_SENTINEL\nACCESS_ROTATED\nACCESS_SENTINEL\n"
	assertResources(disconnectJournal)
	disconnectRevision, err := store.CredentialRevision(ctx, "google-workspace:rpc-test")
	if err != nil {
		t.Fatal(err)
	}
	if err := store.AdmitAttempt(ctx, "google-workspace:rpc-test", disconnectRevision); err != nil {
		t.Fatalf("current revision not admissible before disconnect: %v", err)
	}
	st, err := c.DisconnectGoogle(ctx)
	if err != nil || !st.LocalRemoved {
		t.Fatal(st, err)
	}
	// Bound the asynchronous generation drain; do not close the owner to make
	// disconnect appear successful, or infer post-list publication atomicity.
	drainCtx, drainCancel := context.WithTimeout(ctx, 5*time.Second)
	defer drainCancel()
	for {
		entries, err := os.ReadDir(root)
		if err != nil {
			t.Fatal(err)
		}
		drained := true
		for _, entry := range entries {
			if entry.Name() != "transport.lock" {
				drained = false
			}
		}
		if drained && s.GoogleLifecycle().PrivateToolsState() != "ready" && len(reg.All()) == 0 {
			break
		}
		select {
		case <-drainCtx.Done():
			t.Fatal("fresh disconnect generation did not drain", drainCtx.Err())
		case <-tick.C:
		}
	}
	status, err = c.GoogleStatus(ctx)
	if err != nil || status.CredentialConnected || status.UpstreamState == "ready" || len(reg.All()) != 0 {
		t.Fatalf("fresh disconnect status/catalog: %v %v", status, err)
	}
	raw, err = backend.Read("google-workspace:rpc-test")
	if err != nil {
		t.Fatal(err)
	}
	// Reset before decoding: omitted payload must not retain the earlier value.
	record.Payload = ""
	if err := json.Unmarshal([]byte(raw), &record); err != nil || record.State != "logged-out" || record.Payload != "" || record.Revision == disconnectRevision {
		t.Fatalf("disconnect did not publish a new empty tombstone: %v", err)
	}
	for _, rejected := range []string{disconnectRevision, record.Revision} {
		if err := store.AdmitAttempt(ctx, "google-workspace:rpc-test", rejected); err == nil {
			t.Fatal("post-disconnect revision admitted")
		}
	}
	acceptanceTool(t, ctx, disconnectHandle, true)
	acceptanceTool(t, ctx, reconnectStale, true)
	assertResources(disconnectJournal)
	if refreshes.Load() != 1 {
		t.Fatal("disconnect replayed issuer refresh")
	}
	s.GoogleLifecycle().Close()
}
func googleAcceptanceRPCFixture(t *testing.T, browser func(context.Context, string) error, body string, options ...func(*googleworkspace.LifecycleDependencies)) (*Server, *agentclient.Client) {
	t.Helper()
	return googleAcceptanceScopedRPCFixture(t, browser, body, []string{"openid", "email", "https://www.googleapis.com/auth/tasks.readonly"}, options...)
}

func googleAcceptanceScopedRPCFixture(t *testing.T, browser func(context.Context, string) error, body string, scopes []string, options ...func(*googleworkspace.LifecycleDependencies)) (*Server, *agentclient.Client) {
	t.Helper()
	s := &Server{}
	cfg := config.Config{GoogleWorkspace: config.GoogleWorkspaceConfig{Enabled: true, Connection: "rpc-test", ClientID: "offline-test.apps.googleusercontent.com", ClientSecret: "fake-public-metadata", ScopesApproved: true, Scopes: scopes, Topology: "same-desktop"}}
	deps := googleworkspace.LifecycleDependencies{OpenStore: func(context.Context, string, secrets.Options) (secrets.Store, error) {
		return &rpcGoogleStore{Store: secrets.NewMemory(), revision: "r"}, nil
	}, OpenBrowser: browser, Client: &http.Client{Transport: googleTransport(func(r *http.Request) (*http.Response, error) {
		b := body
		switch r.Method + " " + r.URL.String() {
		case "POST https://oauth2.googleapis.com/token":
			if err := r.ParseForm(); err != nil {
				return nil, err
			}
			switch r.Form.Get("grant_type") {
			case "authorization_code":
			case "refresh_token":
				if r.Form.Get("refresh_token") != "REFRESH_SENTINEL" {
					return nil, fmt.Errorf("unexpected refresh token")
				}
				b = strings.ReplaceAll(strings.ReplaceAll(body, "ACCESS_SENTINEL", "ACCESS_ROTATED"), "REFRESH_SENTINEL", "REFRESH_ROTATED")
			default:
				return nil, fmt.Errorf("unexpected grant")
			}
		case "GET https://openidconnect.googleapis.com/v1/userinfo":
			b = `{"sub":"subject","email":"fake@example.test","email_verified":true}`
		case "POST https://oauth2.googleapis.com/revoke":
			b = ""
		default:
			return nil, fmt.Errorf("unexpected offline endpoint: %s %s", r.Method, r.URL)
		}
		return &http.Response{StatusCode: 200, Body: io.NopCloser(strings.NewReader(b)), Header: make(http.Header)}, nil
	})}}
	for _, option := range options {
		option(&deps)
	}
	err := s.InitializeGoogle(context.Background(), cfg, deps)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { s.Shutdown() })
	l, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	gs := grpc.NewServer()
	proto.RegisterAgentServer(gs, s)
	served := make(chan struct{})
	go func() { defer close(served); _ = gs.Serve(l) }()
	t.Cleanup(func() {
		gs.Stop()
		l.Close()
		select {
		case <-served:
		case <-time.After(5 * time.Second):
			t.Error("gRPC listener did not drain")
		}
	})
	dialCtx, dialCancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer dialCancel()
	c, err := agentclient.Dial(dialCtx, l.Addr().String())
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { c.Close() })
	return s, c
}

// Nonblocking open has no stranded opener goroutine, even with no child reader.
func acceptanceFIFO(ctx context.Context, path string, finished <-chan error) (*os.File, error) {
	tick := time.NewTicker(time.Millisecond)
	defer tick.Stop()
	for {
		select {
		case <-ctx.Done():
			return nil, ctx.Err()
		case err := <-finished:
			return nil, fmt.Errorf("bootstrap ended: %v", err)
		default:
		}
		fd, err := syscall.Open(path, syscall.O_WRONLY|syscall.O_NONBLOCK, 0)
		if err == nil {
			return os.NewFile(uintptr(fd), path), nil
		}
		if err != syscall.ENXIO {
			return nil, err
		}
		select {
		case <-ctx.Done():
			return nil, ctx.Err()
		case err := <-finished:
			return nil, fmt.Errorf("bootstrap ended: %v", err)
		case <-tick.C:
		}
	}
}

func acceptanceTool(t *testing.T, ctx context.Context, reg *agenttools.Registry, stale bool) {
	t.Helper()
	p := &acceptanceProvider{}
	_, err := agent.RunToolLoop(ctx, agent.ToolLoopInput{Provider: p, Registry: reg, Permissions: agent.NewStaticPermissionStore(agent.ModeStrict), UserInput: "list synthetic task lists", PermissionRequester: func(context.Context, string, string, json.RawMessage, llm.Permission, bool) (bool, error) {
		return true, nil
	}})
	if err != nil || p.observedError != stale || p.observedFirst == stale {
		t.Fatalf("tool stale=%v error=%v first=%v err=%v", stale, p.observedError, p.observedFirst, err)
	}
}

func TestGoogleAcceptanceFIFOCleanup(t *testing.T) {
	path := filepath.Join(t.TempDir(), "gate")
	if err := syscall.Mkfifo(path, 0600); err != nil {
		t.Fatal(err)
	}
	ctx, cancel := context.WithCancel(context.Background())
	cancel()
	if f, err := acceptanceFIFO(ctx, path, nil); err == nil || f != nil {
		t.Fatal("canceled open")
	}
	ended := make(chan error, 1)
	ended <- fmt.Errorf("bootstrap failed")
	if f, err := acceptanceFIFO(context.Background(), path, ended); err == nil || f != nil {
		t.Fatal("failed bootstrap open")
	}
	ctx, cancel = context.WithTimeout(context.Background(), 10*time.Millisecond)
	defer cancel()
	if f, err := acceptanceFIFO(ctx, path, nil); err == nil || f != nil {
		t.Fatal("timeout open")
	}
}

func TestGoogleAcceptanceClientClose(t *testing.T) {
	backend := &acceptanceBackend{records: map[string]string{"google-workspace:rpc-test": `{"version":1,"revision":"` + strings.Repeat("0", 64) + `","state":"logged-out"}`}}
	store, err := credentials.NewCoordinatedStore(backend, t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	entered := make(chan string, 1)
	canceled := make(chan struct{})
	browser := func(ctx context.Context, target string) error {
		u, err := url.Parse(target)
		if err != nil {
			return err
		}
		entered <- u.Query().Get("redirect_uri")
		<-ctx.Done()
		close(canceled)
		return ctx.Err()
	}
	_, c := googleAcceptanceRPCFixture(t, browser, "", func(d *googleworkspace.LifecycleDependencies) {
		d.OpenStore = func(context.Context, string, secrets.Options) (secrets.Store, error) { return store, nil }
		d.Client = &http.Client{Transport: googleTransport(func(*http.Request) (*http.Response, error) {
			t.Error("issuer called for canceled login")
			return nil, fmt.Errorf("forbidden")
		})}
	})
	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()
	before, err := store.CredentialRevision(ctx, "google-workspace:rpc-test")
	if err != nil {
		t.Fatal(err)
	}
	events, err := c.ConnectGoogle(ctx)
	if err != nil {
		t.Fatal(err)
	}
	var redirect string
	select {
	case redirect = <-entered:
	case <-ctx.Done():
		t.Fatal(ctx.Err())
	}
	u, _ := url.Parse(redirect)
	// A partial request proves the listener is live and tests server request cleanup.
	conn, err := net.DialTimeout("tcp", u.Host, time.Second)
	if err != nil {
		t.Fatal(err)
	}
	defer conn.Close()
	conn.SetDeadline(time.Now().Add(5 * time.Second))
	if _, err := io.WriteString(conn, "GET /google/callback HTTP/1.1\r\nHost: "+u.Host+"\r\n"); err != nil {
		t.Fatal(err)
	}
	c.Close() // No owner Close and no explicit host startup.
	select {
	case <-canceled:
	case <-ctx.Done():
		t.Fatal(ctx.Err())
	}
	for {
		select {
		case _, ok := <-events:
			if !ok {
				goto drained
			}
		case <-ctx.Done():
			t.Fatal(ctx.Err())
		}
	}
drained:
	var b [1]byte
	if _, err := conn.Read(b[:]); err == nil {
		t.Fatal("pending callback request survived")
	} else if e, ok := err.(net.Error); ok && e.Timeout() {
		t.Fatal("callback cleanup timed out")
	}
	// The closed request observes callback server cleanup without owner Close.

	after, err := store.CredentialRevision(ctx, "google-workspace:rpc-test")
	if err != nil || after != before {
		t.Fatal("canceled login published", err)
	}
	probe, err := net.DialTimeout("tcp", u.Host, time.Second)
	if err == nil {
		probe.Close()
		t.Fatal("callback listener survived")
	}
}
