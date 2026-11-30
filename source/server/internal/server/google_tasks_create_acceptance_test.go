//go:build darwin || linux

package server

import (
	"bytes"
	"context"
	"encoding/json"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/googleworkspace"
	"cercano/source/server/internal/hostsvc/credentials"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/secrets"
)

type tasksCreateProvider struct {
	acceptanceProvider
	observedCreated bool
	reflectedSecret bool
}

func (p *tasksCreateProvider) StreamChat(_ context.Context, req llm.ChatRequest) (llm.StreamReader, error) {
	raw, _ := json.Marshal(req)
	for _, secret := range []string{"ACCESS_SENTINEL", "REFRESH_SENTINEL", "fake-public-metadata"} {
		p.reflectedSecret = p.reflectedSecret || bytes.Contains(raw, []byte(secret))
	}
	p.observedCreated = p.observedCreated || bytes.Contains(raw, []byte("offline-created-id"))
	p.observedError = p.observedError || bytes.Contains(raw, []byte(`"is_error":true`))
	p.calls++
	events := []llm.StreamEvent{{Type: llm.EventMessageStart}}
	if p.calls == 1 {
		events = append(events, llm.StreamEvent{Type: llm.EventToolUseStart, ToolUseID: "synthetic-create", ToolName: "mcp__google-private__manage_task_list"}, llm.StreamEvent{Type: llm.EventToolUseInputDelta, TextDelta: `{"action":"create","title":"Offline list"}`}, llm.StreamEvent{Type: llm.EventToolUseStop})
	} else {
		events = append(events, llm.StreamEvent{Type: llm.EventTextDelta, TextDelta: "done"})
	}
	events = append(events, llm.StreamEvent{Type: llm.EventMessageStop, StopReason: "end_turn"})
	return &acceptanceStream{events: events}, nil
}

func TestGoogleTasksCreateHostAcceptance(t *testing.T) {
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
	for _, name := range []string{"private_admission.py", "private_launcher.py", "upstream_strict.py", "workspace_app.py", "policy_tasks_calendar.py"} {
		prepared, err := os.ReadFile(filepath.Join(repo, "scratch/google-upstream-runtime/strict-copy/cercano_google_strict", name))
		if err != nil {
			t.Fatal(err)
		}
		current, err := os.ReadFile(filepath.Join(repo, "source/server/integrations/google_workspace", name))
		if err != nil || !bytes.Equal(prepared, current) {
			t.Fatalf("stale prepared artifact %s", name)
		}
	}
	for _, ambiguous := range []bool{false, true} {
		name := "success"
		if ambiguous {
			name = "ambiguous"
		}
		t.Run(name, func(t *testing.T) {
			base, err := filepath.EvalSymlinks(os.TempDir())
			if err != nil {
				t.Fatal(err)
			}
			root, err := os.MkdirTemp(base, "gtc-")
			if err != nil {
				t.Fatal(err)
			}
			t.Cleanup(func() {
				entries, err := os.ReadDir(root)
				if err != nil {
					t.Error(err)
					return
				}
				for _, entry := range entries {
					if entry.Name() != "transport.lock" {
						t.Errorf("undrained generation: %s", entry.Name())
					}
				}
				os.Remove(filepath.Join(root, "transport.lock"))
				if err := os.Remove(root); err != nil {
					t.Error(err)
				}
			})
			backend := &acceptanceBackend{records: map[string]string{"google-workspace:rpc-test": `{"version":1,"revision":"` + strings.Repeat("0", 64) + `","state":"logged-out"}`}}
			store, err := credentials.NewCoordinatedStore(backend, t.TempDir())
			if err != nil {
				t.Fatal(err)
			}
			evidence := filepath.Join(t.TempDir(), "resource-events")
			if err := os.WriteFile(evidence, nil, 0600); err != nil {
				t.Fatal(err)
			}
			assertJournal := func(want string) {
				t.Helper()
				got, err := os.ReadFile(evidence)
				if err != nil || string(got) != want {
					t.Fatalf("resource journal mismatch: %q err=%v", got, err)
				}
			}
			reg := agenttools.NewRegistry()
			args := []string{"-I", "-B", filepath.Join(repo, "verification/google-workspace-private/acceptance_fixture.py"), "--events", evidence, "--tasks-create"}
			if ambiguous {
				args = append(args, "--ambiguous")
			}
			const scope = "https://www.googleapis.com/auth/tasks"
			runtime := &googleworkspace.PrivateToolRuntime{Root: root, Executable: python, Args: args, Registry: reg, ToolScopes: map[string][]string{"manage_task_list": {scope}}}
			const tokenBody = `{"access_token":"ACCESS_SENTINEL","refresh_token":"REFRESH_SENTINEL","token_type":"Bearer","expires_in":3600,"scope":"openid email https://www.googleapis.com/auth/tasks"}`
			s, c := googleAcceptanceScopedRPCFixture(t, fakeGoogleBrowser, tokenBody, []string{"openid", "email", scope}, func(d *googleworkspace.LifecycleDependencies) {
				d.OpenStore = func(context.Context, string, secrets.Options) (secrets.Store, error) { return store, nil }
				d.PrivateTools = runtime
			})
			ctx, cancel := context.WithTimeout(context.Background(), 45*time.Second)
			defer cancel()
			ch, err := c.ConnectGoogle(ctx)
			if err != nil {
				t.Fatal(err)
			}
			connected := false
			for event := range ch {
				if event.Err != nil {
					t.Fatal(event.Err)
				}
				connected = event.Status != nil && event.Status.State == "connected"
			}
			if !connected || len(reg.All()) != 0 || s.GoogleLifecycle().PrivateToolsState() == "ready" {
				t.Fatal("connect/explicit activation invariant")
			}
			if err := s.GoogleLifecycle().StartPrivateTools(ctx); err != nil {
				t.Fatal(err)
			}
			tools := reg.All()
			if len(tools) != 1 || tools[0].Name() != "mcp__google-private__manage_task_list" {
				t.Fatal("unexpected create inventory")
			}
			var schema struct {
				Properties map[string]json.RawMessage `json:"properties"`
				Required   []string                   `json:"required"`
				Additional bool                       `json:"additionalProperties"`
			}
			if err := json.Unmarshal(tools[0].Schema(), &schema); err != nil {
				t.Fatal(err)
			}
			if len(schema.Properties) != 2 || schema.Properties["action"] == nil || schema.Properties["title"] == nil || len(schema.Required) != 2 || schema.Additional {
				t.Fatal("unexpected create discovery schema")
			}
			retained := agenttools.NewRegistry()
			retained.MustRegister(tools[0])
			run := func(registry *agenttools.Registry, allow bool) *tasksCreateProvider {
				t.Helper()
				prompts := 0
				p := &tasksCreateProvider{}
				_, err := agent.RunToolLoop(ctx, agent.ToolLoopInput{Provider: p, Registry: registry, Permissions: agent.NewStaticPermissionStore(agent.ModeStrict), UserInput: "create synthetic task list", PermissionRequester: func(_ context.Context, _ string, tool string, args json.RawMessage, _ llm.Permission, _ bool) (bool, error) {
					prompts++
					if tool != "mcp__google-private__manage_task_list" || !bytes.Contains(args, []byte("Offline list")) {
						t.Error("unexpected permission request")
					}
					return allow, nil
				}})
				if p.reflectedSecret {
					t.Fatal("secret reflected into model request")
				}
				if err != nil || prompts != 1 {
					t.Fatalf("permission loop: prompts=%d err=%v", prompts, err)
				}
				return p
			}
			run(reg, false)
			assertJournal("")
			p := run(reg, true)
			if p.observedError != ambiguous || p.observedCreated == ambiguous {
				t.Fatalf("approved result: error=%v created=%v", p.observedError, p.observedCreated)
			}
			const journal = "POST https://tasks.googleapis.com/tasks/v1/users/@me/lists?alt=json\n{\"title\": \"Offline list\"}\n"
			assertJournal(journal)
			// Capture and reject a current ready handle, not a pre-replacement handle.
			if s.GoogleLifecycle().PrivateToolsState() != "ready" || len(reg.All()) != 1 {
				t.Fatal("not a current ready handle")
			}
			st, err := c.DisconnectGoogle(ctx)
			if err != nil || !st.LocalRemoved {
				t.Fatal(st, err)
			}
			drainCtx, stop := context.WithTimeout(ctx, 5*time.Second)
			defer stop()
			tick := time.NewTicker(time.Millisecond)
			defer tick.Stop()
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
				if drained && len(reg.All()) == 0 && s.GoogleLifecycle().PrivateToolsState() != "ready" {
					break
				}
				select {
				case <-drainCtx.Done():
					t.Fatal("disconnect did not drain")
				case <-tick.C:
				}
			}
			p = run(retained, true)
			if !p.observedError || p.observedCreated {
				t.Fatal("retained current handle accepted after disconnect")
			}
			assertJournal(journal)
			status, err := c.GoogleStatus(ctx)
			if err != nil || status.CredentialConnected || status.UpstreamState == "ready" {
				t.Fatal(status, err)
			}
		})
	}
}
