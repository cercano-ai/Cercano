//go:build darwin || linux

package server

import (
	"context"
	"encoding/json"
	"errors"
	"os"
	"path/filepath"
	"reflect"
	"strings"
	"testing"
	"time"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/filelock"
	"cercano/source/server/internal/googleworkspace"
	"cercano/source/server/internal/hostsvc/credentials"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/secrets"
)

const (
	tasksItemScope    = "https://www.googleapis.com/auth/tasks"
	tasksItemReadonly = "https://www.googleapis.com/auth/tasks.readonly"
	tasksItemTool     = "gtasks.tasks_tools.manage_task"
	tasksItemTitle    = "Synthetic task item"
)

// Run only from a private archive with the verified task-item patch, a
// separately prepared runtime and a local-only network barrier.
func TestGoogleTasksItemCreateHostAcceptance(t *testing.T) {
	if os.Getenv("CERCANO_TASKS_ITEM_CREATE_HOST_ACCEPTANCE") != "1" {
		t.Skip("requires CERCANO_TASKS_ITEM_CREATE_HOST_ACCEPTANCE=1 and an isolated pinned stage")
	}
	stage, err := filepath.Abs("../../../..")
	if err != nil {
		t.Fatal(err)
	}
	real, err := filepath.EvalSymlinks(stage)
	if err != nil || real != stage || filepath.Base(filepath.Dir(stage)) != "scratch" || !strings.HasPrefix(filepath.Base(stage), "tasks-item-host.") {
		t.Fatal("run from an independent scratch/tasks-item-host.* stage")
	}
	prepared := filepath.Join(stage, "scratch/google-upstream-runtime")
	for _, path := range []string{stage, filepath.Dir(prepared), prepared, filepath.Join(prepared, "python"), filepath.Join(prepared, "venv"), filepath.Join(prepared, "upstream"), filepath.Join(prepared, "strict-copy")} {
		if info := requireOwnedPreparedEntry(t, path); !info.IsDir() || info.Mode().Perm()&0077 != 0 {
			t.Fatal("stage and runtime components must be private directories")
		}
	}
	python := filepath.Join(prepared, "venv/bin/python")
	interpreter, err := filepath.EvalSymlinks(python)
	if err != nil || !strings.HasPrefix(interpreter, filepath.Join(prepared, "python")+string(os.PathSeparator)) {
		t.Fatal("interpreter must resolve inside the private Python tree")
	}
	if info := requireOwnedPreparedEntry(t, interpreter); !info.Mode().IsRegular() || info.Mode().Perm()&0100 == 0 {
		t.Fatal("private interpreter is not executable")
	}

	for _, mode := range []struct {
		name                               string
		readonlyOnly, withheldWrite, reset bool
	}{
		{name: "approved-create"},
		{name: "ambiguous-reset", reset: true},
		{name: "readonly-is-not-write", readonlyOnly: true},
		{name: "issuer-withheld-write", withheldWrite: true},
	} {
		t.Run(mode.name, func(t *testing.T) {
			tc := sevenAppCase{Tool: tasksItemTool, Args: map[string]any{"action": "create", "task_list_id": "offline_List-123", "title": tasksItemTitle}}
			oauthScopes := []string{"openid", "email", tasksItemScope}
			if mode.readonlyOnly {
				oauthScopes[2] = tasksItemReadonly
			}
			grantedScopes := oauthScopes
			if mode.withheldWrite {
				grantedScopes = []string{"openid", "email", tasksItemReadonly}
			}
			toolScopes := map[string][]string{"manage_task": {tasksItemScope}}
			tokenBytes, _ := json.Marshal(map[string]any{"access_token": "ACCESS_SENTINEL", "refresh_token": "REFRESH_SENTINEL", "token_type": "Bearer", "expires_in": 3600, "scope": strings.Join(grantedScopes, " ")})
			base, err := filepath.EvalSymlinks(os.TempDir())
			if err != nil {
				t.Fatal(err)
			}
			root, err := os.MkdirTemp(base, "gt")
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
				_ = os.Remove(filepath.Join(root, "transport.lock"))
				if err := os.Remove(root); err != nil {
					t.Error(err)
				}
			})
			if _, err := filelock.NewPrivateAuthority(root); err != nil {
				t.Fatalf("unsafe private test root (set TMPDIR to a short ACL-free local directory): %v", err)
			}
			initialRecord := `{"version":1,"revision":"` + strings.Repeat("0", 64) + `","state":"logged-out"}`
			backend := &acceptanceBackend{records: map[string]string{"google-workspace:rpc-test": initialRecord}}
			store, err := credentials.NewCoordinatedStore(backend, t.TempDir())
			if err != nil {
				t.Fatal(err)
			}
			evidence := filepath.Join(t.TempDir(), "resource-events")
			if err := os.WriteFile(evidence, nil, 0600); err != nil {
				t.Fatal(err)
			}
			attempts := filepath.Join(t.TempDir(), "resource-attempts")
			if err := os.WriteFile(attempts, nil, 0600); err != nil {
				t.Fatal(err)
			}
			resets := filepath.Join(t.TempDir(), "response-resets")
			if err := os.WriteFile(resets, nil, 0600); err != nil {
				t.Fatal(err)
			}
			reg := agenttools.NewRegistry()
			args := []string{"-I", "-B", filepath.Join(stage, "verification/google-workspace-private/tasks_item_create_acceptance_fixture.py"), prepared, evidence, attempts, resets, mode.name}
			runtime := &googleworkspace.PrivateToolRuntime{Root: root, Executable: python, Args: args, Registry: reg, ToolScopes: toolScopes}
			s, c := googleAcceptanceScopedRPCFixture(t, fakeGoogleBrowser, string(tokenBytes), oauthScopes, func(d *googleworkspace.LifecycleDependencies) {
				d.OpenStore = func(context.Context, string, secrets.Options) (secrets.Store, error) { return store, nil }
				d.PrivateTools = runtime
			})
			ctx, cancel := context.WithTimeout(context.Background(), 120*time.Second)
			defer cancel()
			ch, err := c.ConnectGoogle(ctx)
			if err != nil {
				t.Fatal(err)
			}
			connected := false
			finalState := ""
			for event := range ch {
				if event.Err != nil {
					t.Fatal("fixture OAuth failed")
				}
				connected = event.Status != nil && event.Status.State == "connected"
				finalState = event.Status.GetState()
			}
			if mode.withheldWrite {
				// The operator approved the scope and the tool requires it, but the
				// issuer did not grant it: nothing may be published or started.
				if connected || finalState != "insufficient-grant" {
					t.Fatalf("withheld issuer grant must end sign-in as insufficient-grant, got %q", finalState)
				}
				record, readErr := backend.Read("google-workspace:rpc-test")
				if readErr != nil || record != initialRecord || strings.Contains(record, "SENTINEL") {
					t.Fatal("withheld issuer grant must not publish a credential record")
				}
				status, statusErr := c.GoogleStatus(ctx)
				if statusErr != nil || status.GetCredentialConnected() || status.GetState() == "connected" || status.GetUpstreamState() == "ready" {
					t.Fatal("withheld issuer grant must leave the account disconnected and tools not ready")
				}
				if startErr := s.GoogleLifecycle().StartPrivateTools(ctx); startErr == nil {
					t.Fatal("private tools must not start without a published credential")
				}
				entries, readErr := os.ReadDir(root)
				if readErr != nil || len(entries) != 0 {
					t.Fatal("withheld issuer grant must not start private transport")
				}
				if len(reg.All()) != 0 || s.GoogleLifecycle().PrivateToolsState() == "ready" {
					t.Fatal("withheld issuer grant must not register tools")
				}
				record, readErr = backend.Read("google-workspace:rpc-test")
				if readErr != nil || record != initialRecord {
					t.Fatal("failed startup must not publish a credential record")
				}
				assertGoogleResourceJournal(t, attempts, "attempts", nil)
				assertGoogleResourceJournal(t, evidence, "validated actions", nil)
				assertGoogleResourceJournal(t, resets, "response resets", nil)
				return
			}
			if !connected || len(reg.All()) != 0 || s.GoogleLifecycle().PrivateToolsState() == "ready" {
				t.Fatal("OAuth must not activate private tools")
			}
			err = s.GoogleLifecycle().StartPrivateTools(ctx)
			if mode.readonlyOnly {
				entries, readErr := os.ReadDir(root)
				if readErr != nil || len(entries) != 0 {
					t.Fatal("missing literal grant must fail before private transport starts")
				}
				if !errors.Is(err, googleworkspace.ErrScopes) || len(reg.All()) != 0 || s.GoogleLifecycle().PrivateToolsState() == "ready" {
					t.Fatalf("missing literal grant did not block private tools: %v", err)
				}
				assertGoogleResourceJournal(t, attempts, "attempts", nil)
				assertGoogleResourceJournal(t, evidence, "validated actions", nil)
				assertGoogleResourceJournal(t, resets, "response resets", nil)
				return
			}
			if err != nil {
				t.Fatal(err)
			}
			tools := reg.All()
			if len(tools) != 1 || tools[0].Name() != tc.name() {
				t.Fatal("unexpected manage_task fixture inventory")
			}
			var schema struct {
				Properties map[string]struct {
					Const string `json:"const"`
				} `json:"properties"`
				Required   []string `json:"required"`
				Additional *bool    `json:"additionalProperties"`
			}
			if err := json.Unmarshal(tools[0].Schema(), &schema); err != nil {
				t.Fatal(err)
			}
			if len(schema.Properties) != 3 || !reflect.DeepEqual(schema.Required, []string{"action", "task_list_id", "title"}) ||
				schema.Additional == nil || *schema.Additional || schema.Properties["action"].Const != "create" {
				t.Fatal("unexpected task-item create discovery schema")
			}
			for name := range tc.Args {
				if _, ok := schema.Properties[name]; !ok {
					t.Fatalf("missing schema property %q", name)
				}
			}
			retained := agenttools.NewRegistry()
			retained.MustRegister(tools[0])
			run := func(registry *agenttools.Registry, allow bool) (*sevenAppProvider, string) {
				t.Helper()
				input, _ := json.Marshal(tc.Args)
				p := &sevenAppProvider{name: tc.name(), input: input}
				prompts := 0
				result, err := agent.RunToolLoop(ctx, agent.ToolLoopInput{Provider: p, Registry: registry, Permissions: agent.NewStaticPermissionStore(agent.ModeStrict), UserInput: "one synthetic Google operation", PermissionRequester: func(_ context.Context, _ string, tool string, args json.RawMessage, _ llm.Permission, _ bool) (bool, error) {
					prompts++
					var got map[string]any
					if tool != tc.name() || json.Unmarshal(args, &got) != nil || !reflect.DeepEqual(got, tc.Args) {
						t.Error("permission prompt must bind exact tool and JSON")
					}
					return allow, nil
				}})
				wantCalls := 2
				if !allow {
					wantCalls = 1
				}
				var errorText string
				for _, message := range result.History {
					for _, block := range message.Blocks {
						if block.Type == llm.BlockToolResult && block.ToolUseRef == "seven-app-call" && block.IsError {
							errorText = block.Content
						}
					}
				}
				if err != nil || prompts != 1 || p.calls != wantCalls {
					t.Fatalf("one-shot permission loop: prompts=%d calls=%d want=%d err=%v", prompts, p.calls, wantCalls, err)
				}
				if p.reflectedSecret {
					t.Fatal("credential reflected to model")
				}
				return p, errorText
			}
			assertJournal := func(sent bool) {
				t.Helper()
				var attempted, validated []map[string]any
				if sent {
					attempted = []map[string]any{{"event": "resource_attempt"}}
					validated = []map[string]any{{"tool": tasksItemTool, "origin": "https://tasks.googleapis.com",
						"method": "POST", "path": "/tasks/v1/lists/offline_List-123/tasks", "body": map[string]any{"title": tasksItemTitle},
						"query": map[string]any{"alt": "json"}}}
				}
				assertGoogleResourceJournal(t, attempts, "attempts", attempted)
				assertGoogleResourceJournal(t, evidence, "validated actions", validated)
				var resetEvents []map[string]any
				if sent && mode.reset {
					resetEvents = []map[string]any{{"event": "connection_reset"}}
				}
				assertGoogleResourceJournal(t, resets, "response resets", resetEvents)
			}
			assertJournal(false)
			if p, text := run(reg, false); text != "user denied execution" || p.observedSuccess {
				t.Fatal("permission denial did not reject execution")
			}
			assertJournal(false)
			p, text := run(reg, true)
			if mode.reset {
				// The MCP host intentionally replaces upstream error text with this generic error.
				if !p.observedError || p.observedSuccess || text != "tool reported an error" {
					t.Fatalf("post-dispatch reset: error=%t success=%t text=%q", p.observedError, p.observedSuccess, text)
				}
			} else if p.observedError || !p.observedSuccess || text != "" || !strings.Contains(p.successContent, tasksItemTitle) ||
				!strings.Contains(p.successContent, "offline-task") || strings.Contains(p.successContent, "never-follow.invalid") ||
				strings.Contains(p.successContent, "untrusted-response-note") {
				t.Fatal("approved task-item create must return the item without untrusted response fields")
			}
			assertJournal(true)
			if s.GoogleLifecycle().PrivateToolsState() != "ready" || len(reg.All()) != 1 {
				t.Fatal("not a current ready generation")
			}
			st, err := c.DisconnectGoogle(ctx)
			if err != nil || !st.LocalRemoved {
				t.Fatal("real client disconnect failed")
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
					t.Fatal("disconnect did not bounded-drain current generation")
				case <-tick.C:
				}
			}
			if p, _ := run(retained, true); !p.observedError || p.observedSuccess {
				t.Fatal("stale manage_task handle accepted after disconnect")
			}
			assertJournal(true)
			status, err := c.GoogleStatus(ctx)
			if err != nil || status.CredentialConnected || status.UpstreamState == "ready" {
				t.Fatal("disconnected status invariant")
			}
		})
	}
}
