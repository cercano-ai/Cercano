//go:build darwin || linux

package server

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"os"
	"path/filepath"
	"reflect"
	"strings"
	"syscall"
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

// Explicit fixture capability, NOT automatic catalog approval. Drive is read-only;
// no Drive write or Sheets values operation is admitted here.
const sevenAppCasesJSON = `[
  {
    "tool": "gtasks.tasks_tools.list_task_lists",
    "args": {},
    "method": "GET",
    "origin": "https://tasks.googleapis.com",
    "path": "/tasks/v1/users/@me/lists",
    "scopes": [
      "https://www.googleapis.com/auth/tasks.readonly"
    ],
    "query": {
      "maxResults": "1000",
      "alt": "json"
    },
    "body": null
  },
  {
    "tool": "gtasks.tasks_tools.get_task_list",
    "args": {
      "task_list_id": "offline-id"
    },
    "method": "GET",
    "origin": "https://tasks.googleapis.com",
    "path": "/tasks/v1/users/@me/lists/offline-id",
    "scopes": [
      "https://www.googleapis.com/auth/tasks.readonly"
    ],
    "query": {
      "alt": "json"
    },
    "body": null
  },
  {
    "tool": "gtasks.tasks_tools.manage_task_list",
    "args": {
      "action": "create",
      "title": "Offline list"
    },
    "method": "POST",
    "origin": "https://tasks.googleapis.com",
    "path": "/tasks/v1/users/@me/lists",
    "scopes": [
      "https://www.googleapis.com/auth/tasks"
    ],
    "query": {
      "alt": "json"
    },
    "body": {
      "title": "Offline list"
    }
  },
  {
    "tool": "gcalendar.calendar_tools.list_calendars",
    "args": {},
    "method": "GET",
    "origin": "https://www.googleapis.com",
    "path": "/calendar/v3/users/me/calendarList",
    "scopes": [
      "https://www.googleapis.com/auth/calendar.readonly"
    ],
    "query": {
      "alt": "json"
    },
    "body": null
  },
  {
    "tool": "gcalendar.calendar_tools.manage_calendar",
    "args": {
      "action": "create",
      "summary": "Offline list"
    },
    "method": "POST",
    "origin": "https://www.googleapis.com",
    "path": "/calendar/v3/calendars",
    "scopes": [
      "https://www.googleapis.com/auth/calendar"
    ],
    "query": {
      "alt": "json"
    },
    "body": {
      "summary": "Offline list"
    }
  },
  {
    "tool": "gdrive.drive_tools.search_drive_files",
    "args": {
      "query": "offline"
    },
    "method": "GET",
    "origin": "https://www.googleapis.com",
    "path": "/drive/v3/files",
    "scopes": [
      "https://www.googleapis.com/auth/drive.readonly"
    ],
    "query": {
      "q": "(fullText contains 'offline') and trashed=false",
      "pageSize": "10",
      "fields": "nextPageToken, incompleteSearch, files(id, name, mimeType, webViewLink, iconLink, modifiedTime, createdTime, size, driveId, lastModifyingUser(displayName, emailAddress), permissions(id, type, role))",
      "supportsAllDrives": "true",
      "includeItemsFromAllDrives": "true",
      "corpora": "allDrives",
      "alt": "json"
    },
    "body": null
  },
  {
    "tool": "gdocs.docs_tools.inspect_doc_structure",
    "args": {
      "document_id": "offline-id"
    },
    "method": "GET",
    "origin": "https://docs.googleapis.com",
    "path": "/v1/documents/offline-id",
    "scopes": [
      "https://www.googleapis.com/auth/documents.readonly"
    ],
    "query": {
      "includeTabsContent": "true",
      "fields": "title,tabs(tabProperties,childTabs,documentTab(documentStyle,namedRanges,headers,footers,body(content(startIndex,endIndex,paragraph(elements(startIndex,endIndex,textRun/content),paragraphStyle,bullet,positionedObjectIds,suggestedPositionedObjectIds),table(tableRows/tableCells(startIndex,endIndex,content),tableStyle),sectionBreak/sectionStyle,tableOfContents))))",
      "alt": "json"
    },
    "body": null
  },
  {
    "tool": "gdocs.docs_tools.create_doc",
    "args": {
      "title": "Offline"
    },
    "method": "POST",
    "origin": "https://docs.googleapis.com",
    "path": "/v1/documents",
    "scopes": [
      "https://www.googleapis.com/auth/documents"
    ],
    "query": {
      "alt": "json"
    },
    "body": {
      "title": "Offline"
    }
  },
  {
    "tool": "gsheets.sheets_tools.get_spreadsheet_info",
    "args": {
      "spreadsheet_id": "offline-id"
    },
    "method": "GET",
    "origin": "https://sheets.googleapis.com",
    "path": "/v4/spreadsheets/offline-id",
    "scopes": [
      "https://www.googleapis.com/auth/spreadsheets.readonly"
    ],
    "query": {
      "fields": "spreadsheetId,properties(title,locale),sheets(properties(title,sheetId,gridProperties(rowCount,columnCount)),conditionalFormats)",
      "alt": "json"
    },
    "body": null
  },
  {
    "tool": "gsheets.sheets_tools.create_spreadsheet",
    "args": {
      "title": "Offline"
    },
    "method": "POST",
    "origin": "https://sheets.googleapis.com",
    "path": "/v4/spreadsheets",
    "scopes": [
      "https://www.googleapis.com/auth/spreadsheets"
    ],
    "query": {
      "fields": "spreadsheetId,spreadsheetUrl,properties(title,locale)",
      "alt": "json"
    },
    "body": {
      "properties": {
        "title": "Offline"
      }
    }
  },
  {
    "tool": "gslides.slides_tools.get_presentation",
    "args": {
      "presentation_id": "offline-id"
    },
    "method": "GET",
    "origin": "https://slides.googleapis.com",
    "path": "/v1/presentations/offline-id",
    "scopes": [
      "https://www.googleapis.com/auth/presentations.readonly"
    ],
    "query": {
      "alt": "json"
    },
    "body": null
  },
  {
    "tool": "gslides.slides_tools.create_presentation",
    "args": {
      "title": "Offline"
    },
    "method": "POST",
    "origin": "https://slides.googleapis.com",
    "path": "/v1/presentations",
    "scopes": [
      "https://www.googleapis.com/auth/presentations"
    ],
    "query": {
      "alt": "json"
    },
    "body": {
      "title": "Offline"
    }
  },
  {
    "tool": "gmail.gmail_tools.search_gmail_messages",
    "args": {
      "query": "offline"
    },
    "method": "GET",
    "origin": "https://gmail.googleapis.com",
    "path": "/gmail/v1/users/me/messages",
    "scopes": [
      "https://www.googleapis.com/auth/gmail.readonly"
    ],
    "query": {
      "q": "offline",
      "maxResults": "10",
      "alt": "json"
    },
    "body": null
  },
  {
    "tool": "gmail.gmail_tools.manage_gmail_label",
    "args": {
      "action": "create",
      "name": "Offline"
    },
    "method": "POST",
    "origin": "https://gmail.googleapis.com",
    "path": "/gmail/v1/users/me/labels",
    "scopes": [
      "https://www.googleapis.com/auth/gmail.labels"
    ],
    "query": {
      "alt": "json"
    },
    "body": {
      "name": "Offline",
      "labelListVisibility": "labelShow",
      "messageListVisibility": "show"
    }
  },
  {
    "tool": "gmail.gmail_tools.send_gmail_message",
    "args": {
      "to": "recipient@example.invalid",
      "subject": "Offline",
      "body": "Offline body",
      "include_signature": false
    },
    "method": "POST",
    "origin": "https://gmail.googleapis.com",
    "path": "/gmail/v1/users/me/messages/send",
    "scopes": [
      "https://www.googleapis.com/auth/gmail.readonly",
      "https://www.googleapis.com/auth/gmail.send"
    ],
    "query": {
      "alt": "json"
    },
    "body": {
      "from": "fake@example.test",
      "to": "recipient@example.invalid",
      "subject": "Offline",
      "text": "Offline body"
    }
  }
]`

type sevenAppCase struct {
	Tool   string            `json:"tool"`
	Args   map[string]any    `json:"args"`
	Scopes []string          `json:"scopes"`
	Method string            `json:"method"`
	Origin string            `json:"origin"`
	Path   string            `json:"path"`
	Query  map[string]string `json:"query"`
	Body   any               `json:"body"`
}

func (c sevenAppCase) name() string {
	parts := strings.Split(c.Tool, ".")
	return "mcp__google-private__" + parts[len(parts)-1]
}

type sevenAppProvider struct {
	acceptanceProvider
	name            string
	input           json.RawMessage
	observedSuccess bool
	successContent  string
	reflectedSecret bool
}

func (p *sevenAppProvider) StreamChat(_ context.Context, req llm.ChatRequest) (llm.StreamReader, error) {
	raw, _ := json.Marshal(req)
	for _, secret := range []string{"ACCESS_SENTINEL", "REFRESH_SENTINEL", "fake-public-metadata"} {
		p.reflectedSecret = p.reflectedSecret || bytes.Contains(raw, []byte(secret))
	}
	for _, message := range req.Messages {
		for _, block := range message.Blocks {
			if block.Type == llm.BlockToolResult && block.ToolUseRef == "seven-app-call" {
				p.observedError = p.observedError || block.IsError
				if !block.IsError && strings.TrimSpace(block.Content) != "" {
					p.observedSuccess = true
					p.successContent = block.Content
				}
			}
		}
	}
	p.calls++
	events := []llm.StreamEvent{{Type: llm.EventMessageStart}}
	if p.calls == 1 {
		events = append(events, llm.StreamEvent{Type: llm.EventToolUseStart, ToolUseID: "seven-app-call", ToolName: p.name}, llm.StreamEvent{Type: llm.EventToolUseInputDelta, TextDelta: string(p.input)}, llm.StreamEvent{Type: llm.EventToolUseStop})
	} else {
		events = append(events, llm.StreamEvent{Type: llm.EventTextDelta, TextDelta: "done"})
	}
	events = append(events, llm.StreamEvent{Type: llm.EventMessageStop, StopReason: "end_turn"})
	return &acceptanceStream{events: events}, nil
}

// Opt-in only. The parent owns sequential Python runtime scheduling; ordinary
// Go compilation/testing MUST NOT start the prepared Python runtime.
func TestGoogleSevenAppHostAcceptance(t *testing.T) {
	runGoogleSelectedHostAcceptance(t, sevenAppCasesJSON, 15, "")
}

// Separate capability: never expands the prior fifteen-tool evidence matrix.
func TestGoogleDocsReplaceHostAcceptance(t *testing.T) {
	runGoogleSelectedHostAcceptance(t, docsReplaceCaseJSON, 1, "--docs-replace")
}

const docsReplaceCaseJSON = `[{
  "tool": "gdocs.docs_tools.find_and_replace_doc",
  "args": {"document_id":"offline-id", "find_text":"{{OFFLINE}}", "replace_text":"Synthetic replacement", "match_case":true, "write_mode":"EDIT"},
  "method":"POST", "origin":"https://docs.googleapis.com",
  "path":"/v1/documents/offline-id:batchUpdate",
  "scopes":["https://www.googleapis.com/auth/documents"],
  "query":{"alt":"json"},
  "body":{"requests":[{"replaceAllText":{"containsText":{"text":"{{OFFLINE}}","matchCase":true},"replaceText":"Synthetic replacement"}}]}
}]`

type googleHostMode struct {
	name, flag      string
	wantError       bool
	wantSuccessText string
	wantExactText   string
	// Substitute the configured OAuth scopes and synthetic grant, not tool requirements.
	insufficientScopes []string
	// Keep the configured (operator-approved) scopes and tool requirements, but
	// have the synthetic issuer grant only these. Distinct from insufficientScopes:
	// this fails at consent publication, before any credential exists.
	withheldGrant []string
	journal       func(sevenAppCase) (attempts, actions []map[string]any)
}

func runGoogleSelectedHostAcceptance(t *testing.T, casesJSON string, ceiling int, fixtureFlag string) {
	t.Helper()
	t.Log("Drive coverage is read-only; no Drive write is admitted or tested. Sheets values are excluded. Fixture ToolSetPolicy is not catalog approval.")
	runGoogleHostAcceptance(t, casesJSON, ceiling, fixtureFlag, []googleHostMode{
		{name: "success", journal: singleActionJournal},
		{name: "ambiguous-post-send", flag: "--ambiguous", wantError: true, journal: singleActionJournal},
	})
}

func singleActionJournal(tc sevenAppCase) (attempts, actions []map[string]any) {
	raw, _ := json.Marshal(tc)
	var want map[string]any
	_ = json.Unmarshal(raw, &want)
	delete(want, "args")
	delete(want, "scopes")
	return []map[string]any{{"event": "resource_attempt"}}, []map[string]any{want}
}

func assertGoogleResourceJournal(t *testing.T, path, label string, expected []map[string]any) {
	t.Helper()
	data, err := os.ReadFile(path)
	if err != nil {
		t.Fatal(err)
	}
	if bytes.Contains(data, []byte("SENTINEL")) {
		t.Fatalf("credential in %s journal", label)
	}
	var lines [][]byte
	if len(data) != 0 {
		lines = bytes.Split(bytes.TrimSpace(data), []byte("\n"))
	}
	if len(lines) != len(expected) {
		t.Fatalf("resource %s: got %d want %d", label, len(lines), len(expected))
	}
	for i, line := range lines {
		var got map[string]any
		if json.Unmarshal(line, &got) != nil || !reflect.DeepEqual(got, expected[i]) {
			t.Fatalf("exact resource %s mismatch at entry %d", label, i)
		}
	}
}

func requireOwnedPreparedEntry(t *testing.T, path string) os.FileInfo {
	t.Helper()
	info, err := os.Lstat(path)
	if err != nil {
		t.Fatal(err)
	}
	stat, ok := info.Sys().(*syscall.Stat_t)
	if !ok || stat.Uid != uint32(os.Getuid()) || info.Mode().Perm()&0022 != 0 || info.Mode()&os.ModeSymlink != 0 {
		t.Fatalf("unsafe prepared runtime entry: %s", path)
	}
	return info
}

func runGoogleHostAcceptance(t *testing.T, casesJSON string, ceiling int, fixtureFlag string, modes []googleHostMode) {
	t.Helper()
	repo, err := filepath.Abs("../../../..")
	if err != nil {
		t.Fatal(err)
	}
	prepared := filepath.Join(repo, "scratch/google-upstream-runtime")
	python := os.Getenv("CERCANO_PRIVATE_UPSTREAM_PYTHON")
	strictFiles := []string{"private_admission.py", "private_launcher.py", "upstream_strict.py", "workspace_app.py", "policy_tasks_calendar.py", "policy_documents.py", "policy_gmail.py", "policy_single_operation.py", "policy_drive_metadata.py", "policy_sheets_add.py", "policy_gmail_draft.py"}
	var preparedEnv string
	switch fixtureFlag {
	case "--gmail-draft":
		preparedEnv = "CERCANO_GMAIL_DRAFT_PREPARED"
	case "--get-events":
		preparedEnv = "CERCANO_CALENDAR_EVENTS_PREPARED"
		strictFiles = append(strictFiles, "policy_calendar_events.py")
	}
	if preparedEnv != "" {
		prepared = os.Getenv(preparedEnv)
		if prepared == "" {
			t.Skipf("requires %s (isolated, owned offline tree)", preparedEnv)
		}
		if !filepath.IsAbs(prepared) {
			t.Fatal("absolute prepared tree required")
		}
		prepared, err = filepath.EvalSymlinks(prepared)
		shared := filepath.Join(repo, "scratch/google-upstream-runtime")
		if err != nil || !strings.HasPrefix(prepared, filepath.Join(repo, "scratch")+string(os.PathSeparator)) ||
			prepared == shared || strings.HasPrefix(prepared, shared+string(os.PathSeparator)) {
			t.Fatal("use an isolated prepared tree under repository scratch, not the shared runtime")
		}
		for _, dir := range []string{prepared, filepath.Join(prepared, "venv"), filepath.Join(prepared, "python"), filepath.Join(prepared, "upstream"), filepath.Join(prepared, "strict-copy")} {
			info := requireOwnedPreparedEntry(t, dir)
			if !info.IsDir() {
				t.Fatal("prepared runtime components must be real directories")
			}
		}
		python = filepath.Join(prepared, "venv/bin/python")
		resolved, err := filepath.EvalSymlinks(python)
		if err != nil || !strings.HasPrefix(resolved, filepath.Join(prepared, "python")+string(os.PathSeparator)) {
			t.Fatal("prepared interpreter must resolve inside the isolated Python tree")
		}
		if info := requireOwnedPreparedEntry(t, resolved); !info.Mode().IsRegular() || info.Mode().Perm()&0100 == 0 {
			t.Fatal("prepared interpreter must be an executable regular file")
		}
	}
	if python == "" {
		t.Skip("requires prepared offline venv; runtime scheduling is parent-owned")
	}
	if !filepath.IsAbs(python) {
		t.Fatal("absolute venv required")
	}
	if _, err := os.Stat(filepath.Join(filepath.Dir(filepath.Dir(python)), "pyvenv.cfg")); err != nil {
		t.Fatal("prepared venv required")
	}
	for _, name := range strictFiles {
		copied, e := os.ReadFile(filepath.Join(prepared, "strict-copy/cercano_google_strict", name))
		if e != nil {
			t.Fatal(e)
		}
		current, e := os.ReadFile(filepath.Join(repo, "source/server/integrations/google_workspace", name))
		if e != nil || !bytes.Equal(copied, current) {
			t.Fatalf("stale strict package: %s", name)
		}
	}
	// The Python pre-import guard additionally compares EVERY manifest tool/helper
	// byte against the pinned source plus exact patch, without regenerating files.
	var cases []sevenAppCase
	if err := json.Unmarshal([]byte(casesJSON), &cases); err != nil {
		t.Fatal(err)
	}
	if len(cases) != ceiling {
		t.Fatal("fixture tuple ceiling changed")
	}
	scopes := []string{"openid", "email"}
	seen := map[string]bool{"openid": true, "email": true}
	toolScopes := map[string][]string{}
	for _, tc := range cases {
		name := strings.TrimPrefix(tc.name(), "mcp__google-private__")
		if _, exists := toolScopes[name]; exists {
			t.Fatal("duplicate fixture tool")
		}
		toolScopes[name] = tc.Scopes
		for _, scope := range tc.Scopes {
			if !seen[scope] {
				scopes = append(scopes, scope)
				seen[scope] = true
			}
		}
	}
	for _, mode := range modes {
		t.Run(mode.name, func(t *testing.T) {
			oauthScopes := scopes
			if mode.insufficientScopes != nil {
				oauthScopes = mode.insufficientScopes
			}
			grantedScopes := oauthScopes
			if mode.withheldGrant != nil {
				if mode.insufficientScopes != nil {
					t.Fatal("withheldGrant and insufficientScopes are separate negatives")
				}
				grantedScopes = mode.withheldGrant
			}
			tokenBytes, _ := json.Marshal(map[string]any{"access_token": "ACCESS_SENTINEL", "refresh_token": "REFRESH_SENTINEL", "token_type": "Bearer", "expires_in": 3600, "scope": strings.Join(grantedScopes, " ")})
			base, err := filepath.EvalSymlinks(os.TempDir())
			if err != nil {
				t.Fatal(err)
			}
			prefix := "gseven-"
			if preparedEnv != "" {
				// Use the caller's temporary area, with a short prefix for Unix sockets.
				// The private host still requires ACL-free ancestors for this root.
				prefix = "g"
			}
			root, err := os.MkdirTemp(base, prefix)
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
			if preparedEnv != "" {
				if _, err := filelock.NewPrivateAuthority(root); err != nil {
					t.Fatalf("unsafe private test root (set TMPDIR to a short ACL-free local directory): %v", err)
				}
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
			args := []string{"-I", "-B", filepath.Join(repo, "verification/google-workspace-private/seven_app_acceptance_fixture.py"), "--events", evidence, "--attempts", attempts}
			if fixtureFlag != "" {
				args = append(args, fixtureFlag)
			}
			if preparedEnv != "" {
				args = append(args, "--prepared", prepared)
			}
			if mode.flag != "" {
				args = append(args, mode.flag)
			}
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
			if mode.withheldGrant != nil {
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
			if mode.insufficientScopes != nil {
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
			if len(reg.All()) != len(cases) {
				t.Fatal("unexpected exact fixture inventory")
			}
			inventory := map[string]bool{}
			retained := agenttools.NewRegistry()
			for _, tool := range reg.All() {
				inventory[tool.Name()] = true
				retained.MustRegister(tool)
				var schema struct {
					Properties map[string]json.RawMessage `json:"properties"`
					Additional bool                       `json:"additionalProperties"`
				}
				if json.Unmarshal(tool.Schema(), &schema) != nil || schema.Additional || schema.Properties["user_google_email"] != nil {
					t.Fatal("unexpected private discovery schema")
				}
				if fixtureFlag == "--gmail-draft" {
					if len(schema.Properties) != len(cases[0].Args) {
						t.Fatal("unexpected draft schema inventory")
					}
					for key := range cases[0].Args {
						if schema.Properties[key] == nil {
							t.Fatalf("missing draft schema property %s", key)
						}
					}
				}
			}
			for _, tc := range cases {
				if !inventory[tc.name()] {
					t.Fatal("missing fixture tool")
				}
			}
			run := func(registry *agenttools.Registry, tc sevenAppCase, allow bool) *sevenAppProvider {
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
			var expectedAttempts, expectedActions []map[string]any
			assertJournal := func() {
				t.Helper()
				// Attempts count even rejected requests; validated actions are a separate journal.
				assertGoogleResourceJournal(t, attempts, "attempts", expectedAttempts)
				assertGoogleResourceJournal(t, evidence, "validated actions", expectedActions)
			}
			// Deny EVERY tool before any approval: a denied prompt must not construct or
			// send a resource action. The journal remains globally empty throughout.
			for _, tc := range cases {
				p := run(reg, tc, false)
				if !p.observedError || p.observedSuccess {
					t.Fatal("denied tool reported success")
				}
				assertJournal()
			}
			for _, tc := range cases {
				p := run(reg, tc, true)
				if p.observedError != mode.wantError || p.observedSuccess == mode.wantError {
					t.Fatalf("result mismatch for %s", tc.Tool)
				}
				if mode.wantSuccessText != "" && !strings.Contains(p.successContent, mode.wantSuccessText) {
					t.Fatalf("missing expected result text for %s", tc.Tool)
				}
				if mode.wantExactText != "" && p.successContent != mode.wantExactText {
					t.Fatalf("unexpected exact result text for %s", tc.Tool)
				}
				attempted, validated := mode.journal(tc)
				expectedAttempts = append(expectedAttempts, attempted...)
				expectedActions = append(expectedActions, validated...)
				assertJournal()
			}
			if s.GoogleLifecycle().PrivateToolsState() != "ready" || len(reg.All()) != len(cases) {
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
			for _, tc := range cases {
				p := run(retained, tc, true)
				if !p.observedError || p.observedSuccess {
					t.Fatal("current ready handle accepted after disconnect")
				}
				assertJournal()
			}
			status, err := c.GoogleStatus(ctx)
			if err != nil || status.CredentialConnected || status.UpstreamState == "ready" {
				t.Fatal("disconnected status invariant")
			}
		})
	}
}
