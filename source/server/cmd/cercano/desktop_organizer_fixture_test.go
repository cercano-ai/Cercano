package main

import (
	"bufio"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"net"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"testing"
	"time"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/server"
	"cercano/source/server/pkg/config"
	pb "cercano/source/server/pkg/proto"
	"google.golang.org/grpc"
)

// Host for the desktop's OrganizerEndToEndWindowTests (Phase 5 final acceptance).
// The real agent Server on loopback over a temporary SQLite store. The desktop's
// own AgentSession calls GetOrganizerCounts, AnalyzeProjectOrganization,
// ApplyOrganizerReview, MutateProjects and UndoProjectAction against it; the
// server runs the real organizer route selection, snapshot, Analyze, validation,
// review registry and batch Apply. Only the model is fake: a deterministic
// inference.Provider installed as the Primary destination through the exported
// SetCloudLLMProvider seam, with the Project organizer task routed to Primary in
// an isolated temporary config file. Synthetic terminal chats only; no
// credentials, account or user data. Stdin carries test control only (never
// analysis):
//
//	seed2 -> SEEDED {json}  (new synthetic terminal chats)
//	calls -> CALLS n        (fake model calls so far)
//	EOF   -> FINAL {json}   (after store verification)
const organizerMarker = "TRANSCRIPT-MARKER-DO-NOT-SEND"

// fakeOrganizerProvider is the fake model. It classifies by the title's leading
// keyword. It prefers an existing project ref, but for odd-numbered chats in a
// later run proposes the existing name as a "new" label (in different case) so
// the validator's prefer-existing consolidation is exercised. "Misc" chats go to
// review. It records whether any request carried tools, IDs, transcripts or paths.
type fakeOrganizerProvider struct {
	mu         sync.Mutex
	calls      int
	violations []string
	forbidden  []string
}

func (f *fakeOrganizerProvider) Name() string                         { return "synthetic-organizer" }
func (f *fakeOrganizerProvider) Capabilities() inference.Capabilities { return inference.Capabilities{} }
func (f *fakeOrganizerProvider) StreamChat(context.Context, inference.Call) (inference.Stream, error) {
	return nil, errors.New("synthetic organizer: streaming not used")
}

func (f *fakeOrganizerProvider) Chat(_ context.Context, call inference.Call) (inference.Result, error) {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.calls++
	if len(call.Tools) > 0 {
		f.violations = append(f.violations, "organizer call offered tools")
	}
	var data strings.Builder
	for _, m := range call.Messages {
		for _, b := range m.Blocks {
			data.WriteString(b.Text)
		}
	}
	for _, bad := range f.forbidden {
		if strings.Contains(data.String(), bad) || strings.Contains(call.System, bad) {
			f.violations = append(f.violations, "request contained forbidden text")
		}
	}
	text, err := f.classify(data.String())
	if err != nil {
		return inference.Result{}, err
	}
	return inference.Result{Blocks: []llm.Block{{Type: llm.BlockText, Text: text}}}, nil
}

func (f *fakeOrganizerProvider) classify(raw string) (string, error) {
	var data struct {
		Projects []struct{ Ref, Name string }          `json:"projects"`
		Chats    []struct{ Ref, Title, Folder string } `json:"chats"`
	}
	if err := json.Unmarshal([]byte(raw), &data); err != nil {
		f.violations = append(f.violations, "data was not JSON")
		return "", err
	}
	byName := map[string]string{}
	for _, p := range data.Projects {
		byName[strings.ToLower(p.Name)] = p.Ref
	}
	type assignment map[string]any
	var out []assignment
	for i, c := range data.Chats {
		key, _, ok := strings.Cut(c.Title, ":")
		key = strings.TrimSpace(key)
		switch {
		case !ok || strings.EqualFold(key, "Misc"):
			out = append(out, assignment{"chat": c.Ref, "review": true})
		case byName[strings.ToLower(key)] != "" && i%2 == 0:
			out = append(out, assignment{"chat": c.Ref, "project": byName[strings.ToLower(key)]})
		case byName[strings.ToLower(key)] != "":
			out = append(out, assignment{"chat": c.Ref, "new_project": strings.ToUpper(key)})
		default:
			out = append(out, assignment{"chat": c.Ref, "new_project": key})
		}
	}
	raw2, err := json.Marshal(map[string]any{"assignments": out})
	return string(raw2), err
}

func TestDesktopOrganizerFixture(t *testing.T) {
	if os.Getenv("CERCANO_DESKTOP_ORGANIZER") == "" {
		t.Skip("run by the desktop window tests")
	}
	if home := os.Getenv("HOME"); home == "" || !strings.HasPrefix(home, os.TempDir()) && !strings.HasPrefix(home, "/tmp") && !strings.HasPrefix(home, "/private/") {
		t.Fatalf("refusing to run without a temporary HOME: %q", home)
	}
	if os.Getenv("CERCANO_DISABLE_CREDENTIALS") != "1" {
		t.Fatal("refusing to run with credentials enabled")
	}
	ctx := context.Background()
	state, err := filepath.EvalSymlinks(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	st, err := conversation.Open(filepath.Join(state, "conversations.db"))
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { _ = st.Close() })

	folders := map[string]string{"Billing": "billing-svc", "Docs": "docs-site", "Infra": "infra-ops", "Misc": "scratch"}
	chats := map[string]string{} // id -> dir
	seed := func(id, title, key string, at time.Time) {
		dir := filepath.Join(state, "work", folders[key])
		if err := os.MkdirAll(dir, 0o700); err != nil {
			t.Fatal(err)
		}
		if err := st.EnsureConversation(ctx, id, dir, ""); err != nil {
			t.Fatal(err)
		}
		// History lists only chats with a persisted turn; the first user turn sets the title.
		if err := st.Append(ctx, conversation.Turn{ID: id + "-u", ConversationID: id, Role: "user", Content: title, CreatedAt: at}); err != nil {
			t.Fatal(err)
		}
		if err := st.Append(ctx, conversation.Turn{ID: id + "-a", ConversationID: id, Role: "assistant", Content: organizerMarker + " " + id, CreatedAt: at.Add(time.Second)}); err != nil {
			t.Fatal(err)
		}
		chats[id] = dir
	}
	base := time.Now().Add(-48 * time.Hour)
	keys := []string{"Billing", "Docs", "Infra"}
	for i := 0; i < 30; i++ {
		k := keys[i%3]
		seed(fmt.Sprintf("term-%02d", i+1), fmt.Sprintf("%s: synthetic task %02d", k, i+1), k, base.Add(time.Duration(i)*time.Minute))
	}
	seed("term-31", "Misc: synthetic note 31", "Misc", base.Add(31*time.Minute))
	seed("term-32", "Misc: synthetic note 32", "Misc", base.Add(32*time.Minute))

	provider := &fakeOrganizerProvider{forbidden: []string{state, organizerMarker, "term-"}}
	srv := server.NewServerWithLogs(agent.NewAgent(nil, nil, agent.WithPersistentStore(st)), nil, nil, nil, nil,
		filepath.Join(state, "routing"), filepath.Join(state, "failures"))
	// Isolated config: the Project organizer task goes to Primary, whose only
	// provider is the fake model. Config first: the cloud slot snapshots it.
	cfg := config.Defaults()
	cfg.TaskAssignments = map[config.Task]config.TaskAssignment{
		config.TaskProjectOrganizer: {Destination: config.DestinationPrimary, Quality: config.CostEconomy},
	}
	if err := srv.SetConfigPersistence(filepath.Join(state, "config", "config.yaml"), cfg); err != nil {
		t.Fatal(err)
	}
	srv.SetCloudLLMProvider(provider)
	transport := grpc.NewServer()
	pb.RegisterAgentServer(transport, srv)
	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	go transport.Serve(listener)
	t.Cleanup(transport.Stop)
	ready, _ := json.Marshal(map[string]string{"address": listener.Addr().String()})
	fmt.Printf("\nREADY %s\n", ready)

	in := bufio.NewScanner(os.Stdin)
	for in.Scan() {
		switch strings.TrimSpace(in.Text()) {
		case "seed2":
			now := time.Now().Add(-time.Hour)
			seed("term-33", "Billing: synthetic follow-up 33", "Billing", now)
			seed("term-34", "Infra: synthetic follow-up 34", "Infra", now.Add(time.Minute))
			seed("term-35", "Docs: synthetic follow-up 35", "Docs", now.Add(2*time.Minute))
			seed("term-36", "Billing: synthetic follow-up 36", "Billing", now.Add(3*time.Minute))
			raw, _ := json.Marshal([]string{"term-33", "term-34", "term-35", "term-36"})
			fmt.Printf("SEEDED %s\n", raw)
		case "calls":
			provider.mu.Lock()
			n := provider.calls
			provider.mu.Unlock()
			fmt.Printf("CALLS %d\n", n)
		}
	}

	// Filing is metadata only: every chat keeps its directory.
	for id, dir := range chats {
		info, err := st.Get(ctx, id)
		if err != nil || info.ProjectDir != dir {
			t.Fatalf("chat %s changed: %+v %v", id, info, err)
		}
	}
	snap, err := st.(conversation.ProjectStore).ProjectSnapshot(ctx, "cercano-agent")
	if err != nil {
		t.Fatal(err)
	}
	names := []string{}
	for _, p := range snap.Projects {
		names = append(names, p.Name)
	}
	provider.mu.Lock()
	summary, _ := json.Marshal(map[string]any{
		"revision": snap.Revision, "projects": names, "memberships": snap.Memberships,
		"providerCalls": provider.calls, "violations": provider.violations,
	})
	provider.mu.Unlock()
	fmt.Printf("FINAL %s\n", summary)
}
