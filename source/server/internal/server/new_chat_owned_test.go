package server

import (
	"context"
	"encoding/json"
	"os"
	"path/filepath"
	"testing"
	"time"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/capabilities"
	"cercano/source/server/internal/capabilities/agentadapter"
	"cercano/source/server/internal/capabilities/builtins"
	"cercano/source/server/internal/llm"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
)

type ownedNewChatFixture struct {
	*newChatFixture
	ctx   context.Context // bound to the approving chat's terminal
	owner broker.Owner
}

// A chat-bound host with a real coexistence store and exact ownership.
func startOwnedNewChatFixture(t *testing.T) *ownedNewChatFixture {
	t.Helper()
	return startOwnedProjectFixture(t, true)
}

func startOwnedProjectFixture(t *testing.T, git bool) *ownedNewChatFixture {
	t.Helper()
	return startOwnedRootFixture(t, git, "", planArgs)
}

// startOwnedRootFixture places the effort (and the Git repository, when git)
// in sub under the conversation folder, and approves with approveArgs.
func startOwnedRootFixture(t *testing.T, git bool, sub, approveArgs string) *ownedNewChatFixture {
	t.Helper()
	srv, ctx, owner, cfgPath := ordinaryPolicyFixture(t)
	base, err := filepath.EvalSymlinks(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	t.Setenv("HOME", filepath.Join(base, "home"))
	t.Setenv("GIT_CONFIG_GLOBAL", os.DevNull)
	t.Setenv("GIT_CONFIG_NOSYSTEM", "1")
	f := &newChatFixture{t: t, srv: srv, store: srv.GenerationStore(), dir: filepath.Join(base, "project"),
		db: filepath.Join(filepath.Dir(cfgPath), "conversations.db"), tool: &folderTool{}, done: make(chan error, 1)}
	project := filepath.Join(f.dir, filepath.FromSlash(sub))
	effort := filepath.Join(project, "efforts", "big-change")
	if err := os.MkdirAll(effort, 0o755); err != nil {
		t.Fatal(err)
	}
	for _, n := range []string{"spec.md", "plan.md"} {
		if err := os.WriteFile(filepath.Join(effort, n), []byte("# "+n+"\n"), 0o644); err != nil {
			t.Fatal(err)
		}
	}
	if git {
		testGit(t, project, "init", "-b", "main")
		testGit(t, project, "config", "user.name", "Test")
		testGit(t, project, "config", "user.email", "test@example.com")
		testGit(t, project, "commit", "--allow-empty", "-m", "base")
	}
	caps := capabilities.NewRegistry(capabilities.Services{Autonomy: f.store, EnterProfile: srv.setSessionProfile})
	builtins.Register(caps)
	reg := agentadapter.BuildAgentRegistry(caps, builtins.AgentAliases(), builtins.CapabilitySynonyms())
	reg.MustRegister(f.tool)
	srv.SetToolRegistry(reg)
	srv.SetPermissions(agent.NewStaticPermissionStore(agent.ModePermissive), agent.NewPendingDecisions())
	f.provider = &twoChatProvider{
		parent: [][]llm.Block{
			toolCall("approve", "request_plan_approval", approveArgs),
			toolCall("execute", "request_autonomous_execution", execArgs),
		},
		child: [][]llm.Block{
			toolCall("work", "folder_work", `{}`),
			toolCall("exit", "request_autonomous_exit", `{"summary":"done","verification":"ran"}`),
			say("child finished"),
		},
	}
	srv.SetCloudLLMProvider(f.provider)
	o := &ownedNewChatFixture{newChatFixture: f, ctx: ctx, owner: owner}
	o.sendOwned("go")
	return o
}

func (f *ownedNewChatFixture) sendOwned(input string) {
	f.stream = &syncStream{ctx: f.ctx}
	stream := f.stream
	go func() {
		f.done <- f.srv.StreamProcessRequest(&proto.ProcessRequestRequest{
			Input: input, ConversationId: f.owner.Conversation, WorkDir: f.dir, DebugMode: true}, stream)
	}()
}

func (f *ownedNewChatFixture) decide(ctx context.Context, conv, tool string) error {
	f.until("prompt "+tool, func() bool {
		for _, p := range f.srv.pendingPrompts.snapshot(conv) {
			if p.ToolUseId == tool {
				return true
			}
		}
		return false
	})
	yes := true
	for _, p := range f.srv.pendingPrompts.snapshot(conv) {
		if p.ToolUseId == tool {
			_, err := f.srv.DecideToolPrompt(ctx, &proto.DecideToolPromptRequest{ConversationId: conv, ToolUseId: tool,
				InputRequestId: p.InputRequestId, Allow: &yes})
			return err
		}
	}
	return status.Error(codes.NotFound, "prompt disappeared")
}

func (f *ownedNewChatFixture) offeredOwned() *proto.PermissionRequired {
	f.t.Helper()
	if err := f.decide(f.ctx, f.owner.Conversation, "approve"); err != nil {
		f.t.Fatal(err)
	}
	return f.ownerPrompt("execute")
}

func (f *ownedNewChatFixture) accept(p *proto.PermissionRequired) *proto.ExecuteInNewChatRequest {
	r := acceptance(p)
	r.ConversationId = f.owner.Conversation
	return r
}

func (f *ownedNewChatFixture) ownerOfChat(id string) (broker.Owner, bool) {
	owners, err := f.srv.ListRetained()
	if err != nil {
		f.t.Fatal(err)
	}
	for _, o := range owners {
		if o.Conversation == id {
			return o, true
		}
	}
	return broker.Owner{}, false
}

// attached returns a terminal attached to a chat this host owns.
func (f *ownedNewChatFixture) attached(conv string) context.Context {
	f.t.Helper()
	if conv == f.owner.Conversation {
		return f.ctx
	}
	owner, ok := f.ownerOfChat(conv)
	if !ok {
		f.t.Fatalf("%s has no owner", conv)
	}
	bound := foregroundBinding(f.t.Context(), owner)
	if _, _, _, err := f.srv.BeginTerminalStream(bound, conv, 0); err != nil {
		f.t.Fatal(err)
	}
	return bound
}

func (f *ownedNewChatFixture) allowOwned(conv, tool string) {
	f.t.Helper()
	if err := f.decide(f.attached(conv), conv, tool); err != nil {
		f.t.Fatal(err)
	}
}

func TestOwnedExecuteInNewChatRunsUnderItsOwnOwnership(t *testing.T) {
	f := startOwnedNewChatFixture(t)
	p := f.offeredOwned()
	offer := p.GetNewChatOffer()
	if offer == nil {
		t.Fatal("chat-bound host made no offer")
	}
	if len(p.DecisionProof) != 0 {
		t.Fatal("bound prompts are authorized by their terminal, not a proof")
	}
	// Only the approving chat's exact, attached terminal may accept.
	stale := f.owner
	stale.Epoch = "stale"
	for name, ctx := range map[string]context.Context{"unbound": t.Context(), "stale": foregroundBinding(t.Context(), stale)} {
		if r, err := f.srv.ExecuteInNewChat(ctx, f.accept(p)); err == nil {
			t.Fatalf("%s accepted: %v", name, r)
		}
	}

	const tries = 4
	replies := make(chan *proto.ExecuteInNewChatResponse, tries)
	for range tries {
		go func() {
			r, err := f.srv.ExecuteInNewChat(f.ctx, f.accept(p))
			if err != nil && status.Code(err) != codes.FailedPrecondition {
				t.Errorf("repeat: %v", err)
			}
			replies <- r
		}()
	}
	var won *proto.ExecuteInNewChatResponse
	for range tries {
		if r := <-replies; r != nil {
			if won != nil || !r.Ok {
				t.Fatalf("replies %v, %v", won, r)
			}
			won = r
		}
	}
	if won == nil {
		t.Fatal("no chat started")
	}
	child := won.NewConversationId
	owner, ok := f.ownerOfChat(child)
	if !ok || owner.Epoch == f.owner.Epoch {
		t.Fatalf("child owner = %v %v", owner, ok)
	}
	f.until("child gate", func() bool { return len(f.srv.pendingPrompts.snapshot(child)) == 1 })
	f.finishParent()

	// The approving chat's terminal has no authority over the new chat.
	if err := f.decide(f.ctx, child, "work"); err == nil {
		t.Fatal("parent terminal answered the child")
	}
	bound := foregroundBinding(t.Context(), owner)
	_, attachment, _, err := f.srv.BeginTerminalStream(bound, child, 0)
	if err != nil {
		t.Fatal(err)
	}
	// Closing a window must not stop or strand a run that is still going.
	l := f.srv.coexistence
	terminal := "terminal"
	l.mu.Lock()
	_, err = f.srv.relinquishLocked(t.Context(), owner, nil, &terminal, nil)
	l.mu.Unlock()
	if status.Code(err) != codes.FailedPrecondition {
		t.Fatalf("release of a running chat: %v", err)
	}
	attachment.Detach()
	if _, attachment, _, err = f.srv.BeginTerminalStream(bound, child, 0); err != nil {
		t.Fatalf("reattach: %v", err)
	}
	defer attachment.Detach()
	gen := f.srv.pendingPrompts.snapshot(child)[0].TurnGeneration
	if err := f.decide(bound, child, "work"); err != nil {
		t.Fatal(err)
	}
	if err := f.decide(bound, child, "exit"); err != nil {
		t.Fatal(err)
	}
	if !f.srv.turnBroker.IsCurrent(child, gen) {
		t.Fatal("answering interrupted the run")
	}
	f.until("child completion", func() bool {
		turns, _ := f.store.GetTurns(context.Background(), child)
		return len(turns) > 0 && turns[len(turns)-1].Content == "child finished"
	})
	if dirs := f.tool.seen(); len(dirs) != 1 || dirs[0] != offer.WorkDir {
		t.Fatalf("child worked in %v", dirs)
	}
	f.until("release after the run", func() bool {
		l.mu.Lock()
		defer l.mu.Unlock()
		_, err := f.srv.relinquishLocked(t.Context(), owner, nil, &terminal, nil)
		return err == nil
	})
	f.until("durable release", func() bool { _, held := f.ownerOfChat(child); return !held })
}

// A host being replaced must not close a run that still needs an answer.
func TestOwnedNewChatSurvivesSupersededHostUntilDone(t *testing.T) {
	f := startOwnedNewChatFixture(t)
	p := f.offeredOwned()
	r, err := f.srv.ExecuteInNewChat(f.ctx, f.accept(p))
	if err != nil || !r.Ok {
		t.Fatalf("%v %v", r, err)
	}
	child := r.NewConversationId
	f.until("child gate", func() bool { return len(f.srv.pendingPrompts.snapshot(child)) == 1 })
	f.finishParent()
	owner, _ := f.ownerOfChat(child)
	if err := f.srv.RetireSupersededCoexistence(t.Context()); err == nil {
		t.Fatal("retired with a live run")
	}
	bound := foregroundBinding(t.Context(), owner)
	_, attachment, _, err := f.srv.BeginTerminalStream(bound, child, 0)
	if err != nil {
		t.Fatalf("run can no longer be answered: %v", err)
	}
	for _, tool := range []string{"work", "exit"} {
		if err := f.decide(bound, child, tool); err != nil {
			t.Fatal(err)
		}
	}
	attachment.Detach()
	f.until("child released", func() bool {
		_ = f.srv.RetireSupersededCoexistence(t.Context())
		l := f.srv.coexistence
		l.mu.Lock()
		defer l.mu.Unlock()
		return l.owners[child] == nil
	})
}

// Superseding with an ordinary message stays possible and ends only that reply.
func TestOwnedNewChatShutdownJoinsRun(t *testing.T) {
	f := startOwnedNewChatFixture(t)
	p := f.offeredOwned()
	r, err := f.srv.ExecuteInNewChat(f.ctx, f.accept(p))
	if err != nil || !r.Ok {
		t.Fatalf("%v %v", r, err)
	}
	f.until("child gate", func() bool { return len(f.srv.pendingPrompts.snapshot(r.NewConversationId)) == 1 })
	f.finishParent()
	stopped := make(chan error, 1)
	go func() { stopped <- f.srv.Shutdown() }()
	select {
	case <-stopped:
	case <-time.After(20 * time.Second):
		t.Fatal("shutdown did not join the new chat")
	}
	if len(f.tool.seen()) != 0 {
		t.Fatal("tool ran during shutdown")
	}
}

func TestPreparedHostStillMakesNoOffer(t *testing.T) {
	s, ctx, owner, _ := preparedWakeFixture(t)
	if s.offerNewChat(ctx, owner.Conversation, "request_autonomous_execution", json.RawMessage(execArgs), t.TempDir()) != nil {
		t.Fatal("prepared host offered a new chat")
	}
}

// The new chat's own attached terminal answers each exact prompt once, without
// a turn. Observers and spent or foreign requests answer nothing.
func TestNewChatOwnerAnswersOnce(t *testing.T) {
	f := startOwnedProjectFixture(t, false)
	r, err := f.srv.ExecuteInNewChat(f.ctx, f.accept(f.offeredOwned()))
	if err != nil || !r.GetOk() {
		t.Fatalf("%v %v", r, err)
	}
	f.finishParent()
	child := r.NewConversationId
	bound := f.attached(child)
	yes, used := true, ""
	for _, tool := range []string{"work", "exit"} {
		var p *proto.PermissionRequired
		f.until(tool, func() bool {
			for _, q := range f.srv.pendingPrompts.snapshot(child) {
				if q.ToolUseId == tool {
					p = q
				}
			}
			return p != nil
		})
		if len(p.DecisionProof) != 0 || p.SupportsExactDecision {
			t.Fatal("observer prompt carries authority")
		}
		decide := func(ctx context.Context, id string) bool {
			r, err := f.srv.DecideToolPrompt(ctx, &proto.DecideToolPromptRequest{ConversationId: child, ToolUseId: tool, InputRequestId: id, Allow: &yes, DecisionProof: make([]byte, 32)})
			return err == nil && r.GetOk()
		}
		if decide(t.Context(), p.InputRequestId) || decide(f.ctx, p.InputRequestId) {
			t.Fatal("observer authorized")
		}
		if used != "" && decide(bound, used) {
			t.Fatal("spent request accepted")
		}
		if !decide(bound, p.InputRequestId) || decide(bound, p.InputRequestId) {
			t.Fatal("exact answer is not one-shot")
		}
		used = p.InputRequestId
	}
	f.until("finish", func() bool { return !f.srv.newChats.busy() })
}

func TestIdleShutdownWaitsForNewChat(t *testing.T) {
	s := &Server{events: newEventHub()}
	if _, ok := s.newChats.begin(); !ok {
		t.Fatal("not admitted")
	}
	done := make(chan struct{}, 1)
	s.EnableIdleShutdown(0, func() { done <- struct{}{} })
	_, stop := s.events.subscribe()
	stop()
	select {
	case <-done:
		t.Fatal("idle shutdown stopped a running new chat")
	case <-time.After(250 * time.Millisecond):
	}
	s.newChats.end()
	select {
	case <-done:
	case <-time.After(2 * time.Second):
		t.Fatal("idle shutdown never ran")
	}
}
