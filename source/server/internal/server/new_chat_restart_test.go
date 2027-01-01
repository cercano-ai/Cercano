package server

import (
	"context"
	"database/sql"
	"encoding/json"
	"errors"
	"net"
	"os"
	"os/exec"
	"path/filepath"
	"sync/atomic"
	"syscall"
	"testing"
	"time"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/capabilities"
	"cercano/source/server/internal/capabilities/agentadapter"
	"cercano/source/server/internal/capabilities/builtins"
	"cercano/source/server/internal/compactiongen"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/recap"
	"cercano/source/server/pkg/config"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc/peer"
)

// A chat-bound host process is killed while a chat it started with Execute in
// new chat waits at its first permission gate; a fresh process then opens the
// same synthetic store. Everything lives in a temporary directory; the model
// and the gated tool are scripted fakes.

const restartHostEnv = "CERCANO_NEW_CHAT_RESTART_HOST"

// restartState is what the first host reports before it is killed.
type restartState struct {
	Parent, Child             broker.Owner
	Project, WorkDir, Marker  string
	ToolUseID, InputRequestID string
	ExecuteToolUse, ExecuteID string
	Destination               proto.NewChatDestinationKind
}

// touchTool records execution on disk so another process can observe it.
type touchTool struct{ marker string }

func (touchTool) Name() string                      { return "folder_work" }
func (touchTool) Description() string               { return "touches a marker" }
func (touchTool) Permission() agenttools.Permission { return agenttools.PermX }
func (touchTool) Schema() json.RawMessage           { return json.RawMessage(`{"type":"object"}`) }
func (t touchTool) Execute(context.Context, json.RawMessage) (*agenttools.Result, error) {
	f, err := os.OpenFile(t.marker, os.O_CREATE|os.O_APPEND|os.O_WRONLY, 0o600)
	if err != nil {
		return nil, err
	}
	_, _ = f.WriteString("ran\n")
	return agenttools.NewTextResult("ok"), f.Close()
}

// countingProvider wraps the scripted provider and counts calls per chat kind.
type countingProvider struct {
	*twoChatProvider
	parentCalls, childCalls atomic.Int32
}

func (p *countingProvider) StreamChat(ctx context.Context, req llm.ChatRequest) (llm.StreamReader, error) {
	if len(req.Messages) > 0 && len(req.Messages[0].Blocks) > 0 && len(req.Messages[0].Blocks[0].Text) >= len("<host:execute-approved-plan/>") &&
		req.Messages[0].Blocks[0].Text[:len("<host:execute-approved-plan/>")] == "<host:execute-approved-plan/>" {
		p.childCalls.Add(1)
	} else {
		p.parentCalls.Add(1)
	}
	return p.twoChatProvider.StreamChat(ctx, req)
}

// startRestartHost builds one chat-bound host over dir's store.
func startRestartHost(t *testing.T, dir, host string, guard func(context.Context, string) (func(), error), provider *countingProvider, marker string) *Server {
	t.Helper()
	path := filepath.Join(dir, "conversations.db")
	o := CoexistenceOptions{StorePath: path, Host: host, Build: "restart-fixture", Contract: conversation.CurrentCoexistenceDeclaration(),
		Reload: func(context.Context, conversation.Store, *conversation.Ownership) error { return nil }, CloseParticipation: func(context.Context) error { return nil }}
	if guard != nil {
		o.RecoveryGuard = guard
		o.ControlAuthorize = func(context.Context) error { return nil }
	}
	l, err := NewCoexistenceServer(t.Context(), o)
	if err != nil {
		t.Fatal(err)
	}
	st := l.coexistence.store
	s := NewServerWithLogs(agent.NewAgent(nil, nil, agent.WithPersistentStore(st)), nil, nil, nil, nil, filepath.Join(dir, host+"-routing"), filepath.Join(dir, host+"-failures"))
	t.Cleanup(func() { _ = s.Shutdown(); _ = st.Close() })
	cfgPath := filepath.Join(dir, "config.yaml")
	cfg, err := config.Load(cfgPath)
	if err != nil {
		t.Fatal(err)
	}
	cfg.Watchdog.Enabled = false
	if err := config.Save(cfg, cfgPath); err != nil {
		t.Fatal(err)
	}
	if cfg, err = config.Load(cfgPath); err != nil {
		t.Fatal(err)
	}
	if err := s.SetConfigPersistence(cfgPath, cfg); err != nil {
		t.Fatal(err)
	}
	if err := s.AttachGenerationLifecycle(l, func(conversation.Store) (*recap.Generator, *compactiongen.Generator) { return nil, nil }); err != nil {
		t.Fatal(err)
	}
	caps := capabilities.NewRegistry(capabilities.Services{Autonomy: s.GenerationStore(), EnterProfile: s.setSessionProfile})
	builtins.Register(caps)
	reg := agentadapter.BuildAgentRegistry(caps, builtins.AgentAliases(), builtins.CapabilitySynonyms())
	reg.MustRegister(touchTool{marker: marker})
	s.SetToolRegistry(reg)
	s.SetPermissions(agent.NewStaticPermissionStore(agent.ModePermissive), agent.NewPendingDecisions())
	s.SetCloudLLMProvider(provider)
	return s
}

func restartFixtureEnv(t *testing.T, base string) {
	t.Setenv("HOME", filepath.Join(base, "home"))
	t.Setenv("GIT_CONFIG_GLOBAL", os.DevNull)
	t.Setenv("GIT_CONFIG_NOSYSTEM", "1")
}

// TestNewChatRestartHostProcess is the first host. It runs only as the child
// process of TestExecuteInNewChatSurvivesHostProcessRestart and never exits by itself.
func TestNewChatRestartHostProcess(t *testing.T) {
	dir := os.Getenv(restartHostEnv)
	if dir == "" {
		t.Skip("child process of TestExecuteInNewChatSurvivesHostProcessRestart")
	}
	restartFixtureEnv(t, dir)
	project := filepath.Join(dir, "project")
	marker := filepath.Join(dir, "tool-ran")
	provider := &countingProvider{twoChatProvider: &twoChatProvider{
		parent: [][]llm.Block{toolCall("approve", "request_plan_approval", planArgs), toolCall("execute", "request_autonomous_execution", execArgs)},
		child:  [][]llm.Block{toolCall("work", "folder_work", `{}`), say("must not be reached")},
	}}
	s := startRestartHost(t, dir, "host-A", nil, provider, marker)
	parent, err := s.Retain(t.Context(), "parent")
	if err != nil {
		t.Fatal(err)
	}
	ctx, ticket, err := s.BeginRetainedWork(t.Context(), parent, broker.PersistenceWork)
	if err != nil {
		t.Fatal(err)
	}
	if err := s.GenerationStore().EnsureConversation(ctx, "parent", "", "ordinary"); err != nil {
		t.Fatal(err)
	}
	ticket.Complete()
	bound := foregroundBinding(t.Context(), parent)
	f := &ownedNewChatFixture{newChatFixture: &newChatFixture{t: t, srv: s, store: s.GenerationStore(), dir: project, done: make(chan error, 1)}, ctx: bound, owner: parent}
	f.sendOwned("go")
	p := f.offeredOwned()
	won, err := s.ExecuteInNewChat(bound, f.accept(p))
	if err != nil || !won.GetOk() {
		t.Fatalf("execute in new chat: %v %v", won, err)
	}
	childID := won.NewConversationId
	f.until("child gate", func() bool { return len(s.pendingPrompts.snapshot(childID)) == 1 })
	f.finishParent()
	child, ok := f.ownerOfChat(childID)
	if !ok {
		t.Fatal("child not owned")
	}
	gate := s.pendingPrompts.snapshot(childID)[0]
	state := restartState{Parent: parent, Child: child, Project: project, WorkDir: won.GetDestination().GetWorkDir(), Marker: marker,
		ToolUseID: gate.ToolUseId, InputRequestID: gate.InputRequestId, ExecuteToolUse: p.ToolUseId, ExecuteID: p.InputRequestId, Destination: p.GetNewChatOffer().GetDestination()}
	b, _ := json.Marshal(state)
	if err := os.WriteFile(filepath.Join(dir, "state.tmp"), b, 0o600); err != nil {
		t.Fatal(err)
	}
	if err := os.Rename(filepath.Join(dir, "state.tmp"), filepath.Join(dir, "state.json")); err != nil {
		t.Fatal(err)
	}
	select {} // killed by the parent test
}

func TestExecuteInNewChatSurvivesHostProcessRestart(t *testing.T) {
	base, err := filepath.EvalSymlinks(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	dir := filepath.Join(base, "state")
	if err := os.Mkdir(dir, 0o700); err != nil {
		t.Fatal(err)
	}
	restartFixtureEnv(t, dir)
	project := filepath.Join(dir, "project")
	effort := filepath.Join(project, "efforts", "big-change")
	if err := os.MkdirAll(effort, 0o755); err != nil {
		t.Fatal(err)
	}
	for _, n := range []string{"spec.md", "plan.md"} {
		if err := os.WriteFile(filepath.Join(effort, n), []byte("# "+n+"\n"), 0o644); err != nil {
			t.Fatal(err)
		}
	}
	testGit(t, project, "init", "-b", "main")
	testGit(t, project, "config", "user.name", "Test")
	testGit(t, project, "config", "user.email", "test@example.com")
	testGit(t, project, "commit", "--allow-empty", "-m", "base")
	if err := conversation.PrepareCoexistence(t.Context(), filepath.Join(dir, "conversations.db")); err != nil {
		t.Fatal(err)
	}

	// First host: a separate OS process, killed without any shutdown.
	cmd := exec.Command(os.Args[0], "-test.run=^TestNewChatRestartHostProcess$", "-test.timeout=120s")
	cmd.Env = append(os.Environ(), restartHostEnv+"="+dir)
	logPath := filepath.Join(base, "host-A.log")
	log, err := os.Create(logPath)
	if err != nil {
		t.Fatal(err)
	}
	defer log.Close()
	cmd.Stdout, cmd.Stderr = log, log
	if err := cmd.Start(); err != nil {
		t.Fatal(err)
	}
	exited := make(chan error, 1)
	go func() { exited <- cmd.Wait() }()
	var state restartState
	for deadline := time.Now().Add(60 * time.Second); ; time.Sleep(20 * time.Millisecond) {
		if b, err := os.ReadFile(filepath.Join(dir, "state.json")); err == nil {
			if err := json.Unmarshal(b, &state); err != nil {
				t.Fatal(err)
			}
			break
		}
		select {
		case err := <-exited:
			out, _ := os.ReadFile(logPath)
			t.Fatalf("first host exited early: %v\n%s", err, out)
		default:
		}
		if time.Now().After(deadline) {
			_ = cmd.Process.Kill()
			out, _ := os.ReadFile(logPath)
			t.Fatalf("first host never reached the gate\n%s", out)
		}
	}
	if err := cmd.Process.Signal(syscall.SIGKILL); err != nil {
		t.Fatal(err)
	}
	if err := <-exited; err == nil {
		t.Fatal("first host exited cleanly; it was meant to be killed")
	}
	if _, err := os.Stat(state.Marker); !os.IsNotExist(err) {
		t.Fatalf("gated tool ran before the restart: %v", err)
	}
	t.Logf("first host killed: parent=%+v child=%+v gate=%s/%s", state.Parent, state.Child, state.ToolUseID, state.InputRequestID)

	// Second host: this process, which never held any capability.
	var guarded []string
	guard := func(_ context.Context, host string) (func(), error) {
		guarded = append(guarded, host)
		if host != state.Parent.Host || cmd.ProcessState == nil || !cmd.ProcessState.Exited() && cmd.ProcessState.Sys().(syscall.WaitStatus).Signal() != syscall.SIGKILL {
			return nil, errors.New("source host not proven absent")
		}
		return func() {}, nil
	}
	provider := &countingProvider{twoChatProvider: &twoChatProvider{parent: [][]llm.Block{say("still here")}, child: [][]llm.Block{say("replayed")}}}
	s := startRestartHost(t, dir, "host-B", guard, provider, state.Marker)
	st := s.GenerationStore()
	ctx := t.Context()

	// Unfinished activity persisted exactly as the dead host left it.
	for _, want := range []broker.Owner{state.Parent, state.Child} {
		own, err := conversation.ReadOwnership(ctx, st, want.Conversation)
		if err != nil || own.Owner != want.Host || own.Epoch != want.Epoch || own.State != "owned" {
			t.Fatalf("%s ownership after kill = %+v %v", want.Conversation, own, err)
		}
	}
	unfinished := func(when string) {
		t.Helper()
		run, err := st.GetActiveAutonomyRun(ctx, state.Child.Conversation)
		if err != nil || run.State != "running" {
			t.Fatalf("%s: child run = %+v %v", when, run, err)
		}
		turns, err := st.GetTurns(ctx, state.Child.Conversation)
		if err != nil || len(turns) != 2 || turns[0].Role != "system" || turns[1].Role != "assistant" {
			t.Fatalf("%s: child turns = %d %v", when, len(turns), err)
		}
		var blocks []llm.Block
		if err := json.Unmarshal([]byte(turns[1].BlocksJSON), &blocks); err != nil || len(blocks) != 1 || blocks[0].ToolUseID != state.ToolUseID {
			t.Fatalf("%s: unanswered tool call = %+v %v", when, blocks, err)
		}
		if _, err := os.Stat(state.Marker); !os.IsNotExist(err) {
			t.Fatalf("%s: gated tool ran: %v", when, err)
		}
		if n := len(s.pendingPrompts.snapshot(state.Child.Conversation)); n != 0 {
			t.Fatalf("%s: restarted host re-raised %d prompts", when, n)
		}
		if n := provider.childCalls.Load(); n != 0 {
			t.Fatalf("%s: child replayed %d model calls", when, n)
		}
	}
	unfinished("after kill")
	if _, err := st.GetActiveAutonomyRun(ctx, state.Parent.Conversation); !errors.Is(err, sql.ErrNoRows) {
		t.Fatalf("approving chat has an active run: %v", err)
	}

	// Permissions held by the dead process are stale here.
	yes := true
	decideChild := func(ctx context.Context) error {
		_, err := s.DecideToolPrompt(ctx, &proto.DecideToolPromptRequest{ConversationId: state.Child.Conversation,
			ToolUseId: state.ToolUseID, InputRequestId: state.InputRequestID, Allow: &yes})
		return err
	}
	if err := decideChild(foregroundBinding(ctx, state.Child)); err == nil {
		t.Fatal("stale child gate approved before recovery")
	}
	reexecute := &proto.ExecuteInNewChatRequest{ConversationId: state.Parent.Conversation, ToolUseId: state.ExecuteToolUse,
		InputRequestId: state.ExecuteID, Destination: state.Destination}
	if r, err := s.ExecuteInNewChat(foregroundBinding(ctx, state.Parent), reexecute); err == nil || r.GetOk() {
		t.Fatalf("stale Execute in new chat accepted: %v %v", r, err)
	}
	// Ordinary acquisition never takes over a crashed owner.
	if _, err := s.Retain(ctx, state.Parent.Conversation); err == nil {
		t.Fatal("plain retain took over the dead host's chat")
	}
	unfinished("after stale decisions")

	// Trusted recovery moves both chats to this host under new epochs.
	loop := peer.NewContext(ctx, &peer.Peer{Addr: &net.TCPAddr{IP: net.IPv4(127, 0, 0, 1), Port: 1}})
	target := s.coexistence.controlIdentity()
	recovered := map[string]broker.Owner{}
	for _, old := range []broker.Owner{state.Parent, state.Child} {
		insp, err := s.LifecycleRecover(loop, &proto.LifecycleRecoverRequest{Target: target, Conversation: old.Conversation})
		if err != nil || insp.GetOwner().GetEpoch() != old.Epoch {
			t.Fatalf("inspect %s: %v %v", old.Conversation, insp, err)
		}
		got, err := s.LifecycleRecover(loop, &proto.LifecycleRecoverRequest{Target: target, Conversation: old.Conversation, ExpectedOwner: insp.Owner, Confirm: true})
		if err != nil || !got.GetReady() || got.GetOwner().GetHost() != "host-B" || got.GetOwner().GetEpoch() == old.Epoch {
			t.Fatalf("recover %s: %v %v", old.Conversation, got, err)
		}
		recovered[old.Conversation] = broker.Owner{Conversation: old.Conversation, Host: got.Owner.Host, Epoch: got.Owner.Epoch}
	}
	for _, h := range guarded {
		if h != "host-A" {
			t.Fatalf("recovery guard consulted for %v", guarded)
		}
	}
	if len(guarded) == 0 {
		t.Fatal("recovery bypassed the death guard")
	}
	// Repeating the confirmation reconfirms idempotently: no further epoch.
	again, err := s.LifecycleRecover(loop, &proto.LifecycleRecoverRequest{Target: target, Conversation: state.Child.Conversation,
		ExpectedOwner: &proto.LifecycleOwner{Conversation: state.Child.Conversation, Host: state.Child.Host, Epoch: state.Child.Epoch}, Confirm: true})
	own, rerr := conversation.ReadOwnership(ctx, st, state.Child.Conversation)
	if want := recovered[state.Child.Conversation]; err != nil || again.GetOwner().GetEpoch() != want.Epoch || rerr != nil || own.Owner != "host-B" || own.Epoch != want.Epoch {
		t.Fatalf("repeated confirmation is not idempotent: %v %v; durable %+v %v", again, err, own, rerr)
	}
	// Recovery is not approval: the old gate stays dead even for the new
	// owner, and the old binding is stale.
	time.Sleep(200 * time.Millisecond)
	if err := decideChild(foregroundBinding(ctx, recovered[state.Child.Conversation])); err == nil {
		t.Fatal("old gate approved by the recovered owner")
	}
	if err := decideChild(foregroundBinding(ctx, state.Child)); err == nil {
		t.Fatal("old binding approved after recovery")
	}
	if r, err := s.ExecuteInNewChat(foregroundBinding(ctx, recovered[state.Parent.Conversation]), reexecute); err == nil || r.GetOk() {
		t.Fatalf("Execute in new chat replayed after recovery: %v %v", r, err)
	}
	unfinished("after recovery")

	// The approving chat is usable on the new host.
	bound := foregroundBinding(ctx, recovered[state.Parent.Conversation])
	f := &ownedNewChatFixture{newChatFixture: &newChatFixture{t: t, srv: s, store: st, dir: state.Project, done: make(chan error, 1)},
		ctx: bound, owner: recovered[state.Parent.Conversation]}
	f.sendOwned("hello again")
	f.finishParent()
	parentTurns, err := st.GetTurns(ctx, state.Parent.Conversation)
	if err != nil || len(parentTurns) == 0 || parentTurns[len(parentTurns)-1].Content != "still here" {
		t.Fatalf("approving chat after restart: %d turns %v", len(parentTurns), err)
	}
	if n := provider.parentCalls.Load(); n != 1 {
		t.Fatalf("approving chat made %d model calls", n)
	}
	unfinished("after the approving chat continued")
	if _, err := os.Stat(state.WorkDir); err != nil {
		t.Fatalf("new chat's worktree lost: %v", err)
	}
}
