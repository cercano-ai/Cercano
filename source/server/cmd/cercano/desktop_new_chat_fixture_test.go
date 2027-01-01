package main

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net"
	"os"
	"os/exec"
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
	"google.golang.org/grpc/metadata"
)

// Hosts for the desktop's NewChatIntegrationTests, which builds and runs this test
// binary. Real handlers, stores, tools and Git; only inference is scripted. All
// state is under the directory the desktop test created.
func TestDesktopNewChatFixture(t *testing.T) {
	mode, state := os.Getenv("CERCANO_DESKTOP_NEW_CHAT"), os.Getenv("CERCANO_DESKTOP_NEW_CHAT_STATE")
	if mode == "" {
		t.Skip("run by the desktop tests")
	}
	state, err := filepath.EvalSymlinks(state)
	if err != nil {
		t.Fatal(err)
	}
	t.Setenv("HOME", filepath.Join(state, "home"))
	t.Setenv("GIT_CONFIG_GLOBAL", os.DevNull)
	t.Setenv("GIT_CONFIG_NOSYSTEM", "1")
	project := filepath.Join(state, "project")
	if _, err := os.Stat(project); err != nil {
		effort := filepath.Join(project, "efforts", "big-change")
		if err := os.MkdirAll(effort, 0o755); err != nil {
			t.Fatal(err)
		}
		for _, name := range []string{"spec.md", "plan.md"} {
			if err := os.WriteFile(filepath.Join(effort, name), []byte("# "+name+"\n"), 0o644); err != nil {
				t.Fatal(err)
			}
		}
		for _, args := range [][]string{{"init", "-b", "main"}, {"config", "user.name", "Test"}, {"config", "user.email", "test@example.com"}, {"commit", "--allow-empty", "-m", "base"}} {
			cmd := exec.Command("git", args...)
			cmd.Dir = project
			if out, err := cmd.CombinedOutput(); err != nil {
				t.Fatalf("git %v: %v %s", args, err, out)
			}
		}
	}
	provider := &newChatScript{release: filepath.Join(state, "release"), nested: mode == "nested"}
	ready := func(values map[string]string) {
		values["project"] = project
		line, _ := json.Marshal(values)
		fmt.Printf("\nREADY %s\n", line)
		_, _ = io.Copy(io.Discard, os.Stdin) // the desktop closes stdin when it is done
	}

	if mode == "restart" {
		serveDesktopRestartHost(t, state, provider, ready)
		return
	}
	if mode == "pinned" || mode == "nested" {
		o, auth := developmentProductionFixture(t)
		cfg, err := config.Load(o.startupAdmission.paths.config)
		if err != nil {
			t.Fatal(err)
		}
		cfg.ExecutionMode = "in_process"
		cfg.LlamaServer.Enabled = true // only marks the scripted open provider ready; the runtime is a fake
		cfg.OpenModel = "fixture-model"
		// Only the open provider is scripted, so helpers must run there too.
		cfg.TaskAssignments = map[config.Task]config.TaskAssignment{config.TaskDispatch: {Destination: config.DestinationLocal, Quality: config.CostStandard}}
		if err := config.Save(cfg, o.startupAdmission.paths.config); err != nil {
			t.Fatal(err)
		}
		startOrdinaryGenerationFixtureWithPolicy(t, o, auth, true, nil, func(srv *server.Server, _ developmentHostOptions, endpoint string, _ func()) {
			srv.SetOpenLLMProvider(provider) // this host has no cloud profile
			owner, err := srv.Retain(context.Background(), "parent")
			if err != nil {
				t.Fatal(err)
			}
			bound := metadata.NewIncomingContext(context.Background(), metadata.Pairs("cercano-host-instance", owner.Host,
				"cercano-conversation-id", owner.Conversation, "cercano-ownership-epoch", owner.Epoch, "cercano-terminal-attachment", "setup"))
			if r, err := srv.SetPermissionMode(bound, &pb.SetPermissionModeRequest{Mode: string(agent.ModeStrict)}); err != nil || !r.GetOk() {
				t.Fatal(r, err)
			}
			// The shared fixture's watchdog panics on inference; supervision is not under test here.
			if _, err := srv.UpdateConfig(bound, &pb.UpdateConfigRequest{WatchdogEnabled: "false"}); err != nil {
				t.Fatal(err)
			}
			// Resume chat finds its host through the published target.
			if err := publishCurrentTarget(o.State, launchSelection{Identity: o.Identity, Endpoint: endpoint,
				TokenFile: filepath.Join(filepath.Dir(o.State), "token")}); err != nil {
				t.Fatal(err)
			}
			selection := filepath.Join(o.State, "session.json")
			if err := launchExclusive(selection, launchSelection{Identity: o.Identity, Endpoint: endpoint,
				TokenFile: filepath.Join(filepath.Dir(o.State), "token"), Conversation: owner.Conversation, Epoch: owner.Epoch}); err != nil {
				t.Fatal(err)
			}
			ready(map[string]string{"selection": selection})
		})
		return
	}

	store, err := conversation.Open(filepath.Join(state, "conversations.db"))
	if err != nil {
		t.Fatal(err)
	}
	defer store.Close()
	if mode == "legacy" {
		seedUnboundRun(t, store, project)
	}
	srv := server.NewServerWithLogs(agent.NewAgent(nil, nil, agent.WithPersistentStore(store)), nil, nil, nil, nil,
		filepath.Join(state, "routing"), filepath.Join(state, "failures"))
	defer srv.Shutdown()
	if err := srv.SetConfigPersistence("", config.Config{CloudModel: "test-model"}); err != nil {
		t.Fatal(err)
	}
	srv.SetPermissions(agent.NewStaticPermissionStore(agent.ModeStrict), agent.NewPendingDecisions())
	srv.SetCloudLLMProvider(provider)
	srv.InstallCapabilities()
	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	transport := grpc.NewServer()
	pb.RegisterAgentServer(transport, srv)
	go transport.Serve(listener)
	defer transport.Stop()
	ready(map[string]string{"address": listener.Addr().String()})
}

// seedUnboundRun leaves what an older agent stored when it started a plan in a
// new chat without being able to prove who owned it.
func seedUnboundRun(t *testing.T, store conversation.Store, project string) {
	ctx := context.Background()
	if _, err := store.Get(ctx, "old-run"); err == nil {
		return
	}
	if err := store.EnsureConversation(ctx, "old-source", project, ""); err != nil {
		t.Fatal(err)
	}
	// A chat without messages is not listed.
	if err := store.Append(ctx, conversation.Turn{ConversationID: "old-source", Role: "user", Content: "Plan it"}); err != nil {
		t.Fatal(err)
	}
	err := store.(interface {
		CreateExecutionChat(context.Context, conversation.ExecutionChat) error
	}).CreateExecutionChat(ctx, conversation.ExecutionChat{ID: "old-run", SourceID: "old-source", Title: "Old run", ProjectDir: project, WorkDir: project,
		Run: conversation.AutonomyRun{RunID: "old", State: "running", BriefJSON: `{"goal":"ship it"}`}})
	if err != nil {
		t.Fatal(err)
	}
	for _, turn := range []conversation.Turn{{Role: "system", Content: "<host:execute-approved-plan/>\nplan"}, {Role: "assistant", Content: "Earlier work."}} {
		turn.ConversationID = "old-run"
		if err := store.Append(ctx, turn); err != nil {
			t.Fatal(err)
		}
	}
}

// newChatScript answers by how many replies the chat already holds, so both chats
// can run at once. The last reply stops halfway until the release file exists.
type newChatScript struct {
	mu      sync.Mutex
	release string
	nested  bool // the new chat delegates; its helper needs a confirmation
}

func (*newChatScript) Name() string { return "new-chat" }
func (*newChatScript) Capabilities() inference.Capabilities {
	return inference.Capabilities{SupportsTools: true}
}
func (*newChatScript) Chat(context.Context, llm.ChatRequest) (llm.ChatResponse, error) {
	return llm.ChatResponse{}, errors.New("not scripted")
}
func (p *newChatScript) StreamChat(ctx context.Context, req llm.ChatRequest) (llm.StreamReader, error) {
	call := func(text, id, name, args string) []llm.StreamEvent {
		return []llm.StreamEvent{{Type: llm.EventMessageStart}, {Type: llm.EventTextDelta, TextDelta: text},
			{Type: llm.EventToolUseStart, ToolUseID: id, ToolName: name}, {Type: llm.EventToolUseInputDelta, TextDelta: args},
			{Type: llm.EventToolUseStop}, {Type: llm.EventMessageStop, StopReason: "tool_use"}}
	}
	parent := [][]llm.StreamEvent{
		call("Plan ready.", "approve", "request_plan_approval", `{"effort":"efforts/big-change","summary":"s"}`),
		call("Shall I start?", "execute", "request_autonomous_execution", `{"effort":"efforts/big-change","goal":"ship it","done_when":["tests pass"]}`),
		{{Type: llm.EventMessageStart}, {Type: llm.EventTextDelta, TextDelta: "It runs elsewhere."}, {Type: llm.EventMessageStop, StopReason: "end_turn"}},
	}
	child := [][]llm.StreamEvent{
		call("Reading the plan.", "work", "RunCommand", `{"cmd":["touch","done.txt"]}`),
		call("Finished the work.", "exit", "request_autonomous_exit", `{"summary":"done","verification":"ran"}`),
		{{Type: llm.EventMessageStart}, {Type: llm.EventTextDelta, TextDelta: "First half"}, {Type: llm.EventTextDelta, TextDelta: " and second half."},
			{Type: llm.EventMessageStop, StopReason: "end_turn"}},
	}
	script := parent
	step := 0
	for _, m := range req.Messages {
		if m.Role == llm.RoleAssistant {
			step++
		}
		for _, b := range m.Blocks {
			if strings.HasPrefix(b.Text, "<host:execute-approved-plan/>") {
				script = child
			}
		}
	}
	if p.nested {
		say := []llm.StreamEvent{{Type: llm.EventMessageStart}, {Type: llm.EventTextDelta, TextDelta: "Delegated."}, {Type: llm.EventMessageStop, StopReason: "end_turn"}}
		first := req.Messages[0].Blocks[0].Text
		switch {
		case strings.HasPrefix(first, "<host:execute-approved-plan/>") && step == 0:
			return &newChatReader{ctx: ctx, events: call("Reading the plan.", "launch", "dispatch", `{"task":"tidy up","tools":["RunCommand"]}`)}, nil
		case first == "tidy up" && step == 0:
			return &newChatReader{ctx: ctx, events: call("Tidying.", "call_0", "RunCommand", `{"cmd":["git","stash","push","--include-untracked"]}`)}, nil
		case first == "tidy up" || strings.HasPrefix(first, "<host:execute-approved-plan/>"):
			return &newChatReader{ctx: ctx, events: say}, nil
		}
	}
	if step >= len(script) {
		return nil, fmt.Errorf("script exhausted at step %d", step)
	}
	r := &newChatReader{ctx: ctx, events: script[step]}
	if len(script) == len(child) && step == 2 && len(script[step]) == 4 {
		r.release = p.release
	}
	return r, nil
}

type newChatReader struct {
	ctx     context.Context
	events  []llm.StreamEvent
	release string
	sent    int
}

func (*newChatReader) Close() error { return nil }
func (r *newChatReader) Next() (llm.StreamEvent, bool, error) {
	for r.release != "" && r.sent == 2 {
		if _, err := os.Stat(r.release); err == nil {
			break
		}
		select {
		case <-r.ctx.Done():
			return llm.StreamEvent{}, false, r.ctx.Err()
		case <-time.After(10 * time.Millisecond):
		}
	}
	if r.sent == len(r.events) {
		return llm.StreamEvent{}, false, nil
	}
	r.sent++
	return r.events[r.sent-1], true, nil
}
