//go:build darwin || linux

package server

import (
	"context"
	"crypto/sha256"
	"encoding/json"
	"errors"
	"fmt"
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
	sheetsReadScope  = "https://www.googleapis.com/auth/spreadsheets.readonly"
	sheetsWriteScope = "https://www.googleapis.com/auth/spreadsheets"
	sheetsReadTool   = "gsheets.sheets_tools.read_sheet_values"
	sheetsReadRange  = "'O''Brien ! 月'!B2:C2"
	sheetsReadMask   = "sheets(properties(title),data(startRow,startColumn,rowData(values(effectiveValue(errorValue(type,message))))))"
)

func TestGoogleSheetsReadHostAcceptance(t *testing.T) {
	prepared := os.Getenv("CERCANO_SHEETS_READ_PREPARED")
	if prepared == "" {
		t.Skip("requires CERCANO_SHEETS_READ_PREPARED (isolated offline tree)")
	}
	repo, err := filepath.Abs("../../../..")
	if err != nil {
		t.Fatal(err)
	}
	repo, err = filepath.EvalSymlinks(repo)
	if err != nil {
		t.Fatal(err)
	}
	if !filepath.IsAbs(prepared) {
		t.Fatal("absolute prepared tree required")
	}
	real, err := filepath.EvalSymlinks(prepared)
	if err != nil || real != filepath.Clean(prepared) || filepath.Dir(real) != filepath.Join(repo, "scratch") || !strings.HasPrefix(filepath.Base(real), "sheets-host.") {
		t.Fatal("use a real, independent scratch/sheets-host.* tree")
	}
	for _, leaf := range []string{"", "python", "venv", "upstream", "strict-copy"} {
		if info := requireOwnedPreparedEntry(t, filepath.Join(real, leaf)); !info.IsDir() || info.Mode().Perm()&0077 != 0 {
			t.Fatal("prepared runtime components must be private directories")
		}
	}
	python := filepath.Join(real, "venv/bin/python")
	interpreter, err := filepath.EvalSymlinks(python)
	if err != nil || !strings.HasPrefix(interpreter, filepath.Join(real, "python")+string(os.PathSeparator)) {
		t.Fatal("interpreter must resolve inside the private Python tree")
	}
	if info := requireOwnedPreparedEntry(t, interpreter); !info.Mode().IsRegular() || info.Mode().Perm()&0100 == 0 {
		t.Fatal("private interpreter is not executable")
	}
	const integration = "source/server/integrations/google_workspace"
	source := filepath.Join(repo, integration)
	switch os.Getenv("CERCANO_SHEETS_READ_SOURCE") {
	case "maintained":
		t.Log("Sheets host acceptance source: maintained integration")
	case "candidate":
		candidate := filepath.Join(repo, "scratch/sheets-calendar.RqifyQ05")
		verifySheetsReadCandidate(t, candidate)
		source = filepath.Join(candidate, "candidate", integration)
		t.Log("Sheets host acceptance source: verified scratch/sheets-calendar.RqifyQ05 candidate (not maintained-source acceptance)")
	default:
		t.Fatal("explicit CERCANO_SHEETS_READ_SOURCE=candidate or maintained required")
	}

	for _, mode := range []struct {
		name                          string
		steps                         int
		successText                   string
		configuredWrite, withheldRead bool
	}{
		{name: "ordinary", steps: 1, successText: "2\tSynthetic cell\thttps://never-follow.invalid/cell"},
		{name: "cell-error", steps: 2, successText: "Synthetic zero divisor"},
		{name: "malformed-detail", steps: 2},
		{name: "invalid-range"},
		{name: "write-scope-is-not-readonly", configuredWrite: true},
		{name: "issuer-withheld-readonly", withheldRead: true},
	} {
		t.Run(mode.name, func(t *testing.T) {
			tc := sevenAppCase{Tool: sheetsReadTool, Args: map[string]any{"spreadsheet_id": "offline-sheet_1", "range_name": sheetsReadRange}}
			if mode.name == "invalid-range" {
				tc.Args["range_name"] = "B2:C2"
			}
			oauthScopes := []string{"openid", "email", sheetsReadScope}
			if mode.configuredWrite {
				oauthScopes[2] = sheetsWriteScope
			}
			grantedScopes := oauthScopes
			if mode.withheldRead {
				grantedScopes = []string{"openid", "email", sheetsWriteScope}
			}
			toolScopes := map[string][]string{"read_sheet_values": {sheetsReadScope}}
			tokenBytes, _ := json.Marshal(map[string]any{"access_token": "ACCESS_SENTINEL", "refresh_token": "REFRESH_SENTINEL", "token_type": "Bearer", "expires_in": 3600, "scope": strings.Join(grantedScopes, " ")})
			base, err := filepath.EvalSymlinks(os.TempDir())
			if err != nil {
				t.Fatal(err)
			}
			root, err := os.MkdirTemp(base, "gs")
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
			reg := agenttools.NewRegistry()
			args := []string{"-I", "-B", filepath.Join(repo, "verification/google-workspace-private/sheets_read_acceptance_fixture.py"), prepared, source, evidence, attempts, mode.name}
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
			if mode.withheldRead {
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
				return
			}
			if !connected || len(reg.All()) != 0 || s.GoogleLifecycle().PrivateToolsState() == "ready" {
				t.Fatal("OAuth must not activate private tools")
			}
			err = s.GoogleLifecycle().StartPrivateTools(ctx)
			if mode.configuredWrite {
				entries, readErr := os.ReadDir(root)
				if readErr != nil || len(entries) != 0 {
					t.Fatal("missing literal grant must fail before private transport starts")
				}
				if !errors.Is(err, googleworkspace.ErrScopes) || len(reg.All()) != 0 || s.GoogleLifecycle().PrivateToolsState() == "ready" {
					t.Fatalf("missing literal grant did not block private tools: %v", err)
				}
				assertGoogleResourceJournal(t, attempts, "attempts", nil)
				assertGoogleResourceJournal(t, evidence, "validated actions", nil)
				return
			}
			if err != nil {
				t.Fatal(err)
			}
			tools := reg.All()
			if len(tools) != 1 || tools[0].Name() != tc.name() {
				t.Fatal("unexpected Sheets fixture inventory")
			}
			retained := agenttools.NewRegistry()
			retained.MustRegister(tools[0])
			run := func(registry *agenttools.Registry, allow bool) *sevenAppProvider {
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
				if !allow && err == nil {
					// Denial stops the turn; it is not sent to another model call.
					wantCalls = 1
					for _, message := range result.History {
						for _, block := range message.Blocks {
							if block.Type == llm.BlockToolResult && block.ToolUseRef == "seven-app-call" && block.IsError && block.Content == "user denied execution" {
								p.observedError = true
							}
						}
					}
				}
				if err != nil || prompts != 1 || p.calls != wantCalls {
					t.Fatalf("one-shot permission loop: prompts=%d calls=%d want=%d err=%v", prompts, p.calls, wantCalls, err)
				}
				if p.reflectedSecret {
					t.Fatal("credential reflected to model")
				}
				return p
			}
			assertJournal := func(steps int) {
				t.Helper()
				var attempted, validated []map[string]any
				for i := 0; i < steps; i++ {
					attempted = append(attempted, map[string]any{"event": "resource_attempt"})
					path := "/v4/spreadsheets/offline-sheet_1/values/%27O%27%27Brien%20%21%20%E6%9C%88%27%21B2%3AC2"
					query := map[string]any{"alt": "json"}
					if i == 1 {
						path = "/v4/spreadsheets/offline-sheet_1"
						query["ranges"], query["fields"], query["includeGridData"] = sheetsReadRange, sheetsReadMask, "true"
					}
					validated = append(validated, map[string]any{"tool": sheetsReadTool, "origin": "https://sheets.googleapis.com",
						"method": "GET", "path": path, "query": query, "body": nil})
				}
				assertGoogleResourceJournal(t, attempts, "attempts", attempted)
				assertGoogleResourceJournal(t, evidence, "validated actions", validated)
			}
			assertJournal(0)
			if p := run(reg, false); !p.observedError || p.observedSuccess {
				t.Fatal("permission denial did not reject execution")
			}
			assertJournal(0)
			p := run(reg, true)
			wantError := mode.successText == ""
			if p.observedError != wantError || p.observedSuccess == wantError || !strings.Contains(p.successContent, mode.successText) {
				t.Fatalf("unexpected Sheets result in %s (tool error=%t, tool success=%t)", mode.name, p.observedError, p.observedSuccess)
			}
			assertJournal(mode.steps)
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
			if p := run(retained, true); !p.observedError || p.observedSuccess {
				t.Fatal("stale Sheets handle accepted after disconnect")
			}
			assertJournal(mode.steps)
			status, err := c.GoogleStatus(ctx)
			if err != nil || status.CredentialConnected || status.UpstreamState == "ready" {
				t.Fatal("disconnected status invariant")
			}
		})
	}
}

// Check the bound manifest, all listed bytes, and the exact candidate source inventory.
func verifySheetsReadCandidate(t *testing.T, candidate string) {
	t.Helper()
	manifest, err := os.ReadFile(filepath.Join(candidate, "tree.candidate.sha256"))
	if err != nil || fmt.Sprintf("%x", sha256.Sum256(manifest)) != "c7f711f3ccb00fa23f022fb333795a42e7cd18eb9b9c62e331947f9f29e5ec2d" {
		t.Fatal("candidate source manifest differs from the verified snapshot")
	}
	tree := filepath.Join(candidate, "candidate")
	checked := map[string]bool{}
	for _, line := range strings.Split(strings.TrimSpace(string(manifest)), "\n") {
		digest, name, ok := strings.Cut(line, "  ")
		if !ok || !strings.HasPrefix(name, "source/") || filepath.Clean(name) != name || checked[name] {
			t.Fatal("invalid candidate manifest entry")
		}
		data, err := os.ReadFile(filepath.Join(tree, name))
		if err != nil || fmt.Sprintf("%x", sha256.Sum256(data)) != digest {
			t.Fatalf("candidate source mismatch: %s", name)
		}
		checked[name] = true
	}
	if err := filepath.WalkDir(filepath.Join(tree, "source"), func(path string, entry os.DirEntry, err error) error {
		if err != nil {
			return err
		}
		if entry.IsDir() {
			return nil
		}
		name, err := filepath.Rel(tree, path)
		if err != nil || !entry.Type().IsRegular() || !checked[name] {
			return fmt.Errorf("unlisted/nonregular candidate source: %s", path)
		}
		delete(checked, name)
		return nil
	}); err != nil || len(checked) != 0 {
		t.Fatalf("candidate source inventory mismatch: %v", err)
	}
}
