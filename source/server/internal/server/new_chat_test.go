package server

import (
	"context"
	"database/sql"
	"encoding/json"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"sync"
	"testing"
	"time"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/capabilities"
	"cercano/source/server/internal/capabilities/agentadapter"
	"cercano/source/server/internal/capabilities/builtins"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/llm"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
)

const (
	planArgs = `{"effort":"efforts/big-change","summary":"s"}`
	execArgs = `{"effort":"efforts/big-change","goal":"ship it","done_when":["tests pass"]}`
)

// twoChatProvider scripts the approving chat and the new chat separately, so
// both can run at once.
type twoChatProvider struct {
	mu            sync.Mutex
	parent, child [][]llm.Block
	childInput    string
}

func (p *twoChatProvider) Name() string                         { return "two-chat" }
func (p *twoChatProvider) Capabilities() inference.Capabilities { return inferenceCapabilities() }
func (p *twoChatProvider) Chat(context.Context, llm.ChatRequest) (llm.ChatResponse, error) {
	return llm.ChatResponse{}, &scriptExhaustedErr{}
}
func (p *twoChatProvider) StreamChat(_ context.Context, req llm.ChatRequest) (llm.StreamReader, error) {
	p.mu.Lock()
	defer p.mu.Unlock()
	queue := &p.parent
	if first := req.Messages[0].Blocks[0].Text; strings.HasPrefix(first, "<host:execute-approved-plan/>") {
		queue, p.childInput = &p.child, first
	}
	if len(*queue) == 0 {
		return nil, &scriptExhaustedErr{}
	}
	blocks := (*queue)[0]
	*queue = (*queue)[1:]
	return &scriptedStream{events: blocksToEvents(blocks)}, nil
}

type folderTool struct {
	mu   sync.Mutex
	dirs []string
}

func (f *folderTool) Name() string                      { return "folder_work" }
func (f *folderTool) Description() string               { return "records its folder" }
func (f *folderTool) Permission() agenttools.Permission { return agenttools.PermX }
func (f *folderTool) Schema() json.RawMessage           { return json.RawMessage(`{"type":"object"}`) }
func (f *folderTool) Execute(ctx context.Context, _ json.RawMessage) (*agenttools.Result, error) {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.dirs = append(f.dirs, agenttools.WorkDirFromContext(ctx))
	return agenttools.NewTextResult("ok"), nil
}
func (f *folderTool) seen() []string {
	f.mu.Lock()
	defer f.mu.Unlock()
	return append([]string(nil), f.dirs...)
}

func toolCall(id, name, args string) []llm.Block {
	return []llm.Block{{Type: llm.BlockToolUse, ToolUseID: id, ToolName: name, ToolInput: json.RawMessage(args)}}
}
func say(text string) []llm.Block { return []llm.Block{{Type: llm.BlockText, Text: text}} }

type newChatFixture struct {
	t        *testing.T
	srv      *Server
	store    conversation.Store
	provider *twoChatProvider
	tool     *folderTool
	db, dir  string
	stream   *syncStream
	done     chan error
}

func testGit(t *testing.T, dir string, args ...string) string {
	t.Helper()
	cmd := exec.Command("git", args...)
	cmd.Dir = dir
	out, err := cmd.CombinedOutput()
	if err != nil {
		t.Fatalf("git %v: %v\n%s", args, err, out)
	}
	return strings.TrimSpace(string(out))
}

// startNewChatFixture runs an ordinary host, which cannot prove who owns a chat.
func startNewChatFixture(t *testing.T, git bool) *newChatFixture {
	t.Helper()
	base, err := filepath.EvalSymlinks(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	t.Setenv("HOME", filepath.Join(base, "home"))
	t.Setenv("GIT_CONFIG_GLOBAL", os.DevNull)
	t.Setenv("GIT_CONFIG_NOSYSTEM", "1")
	f := &newChatFixture{t: t, dir: filepath.Join(base, "project"), db: filepath.Join(base, "c.db"), tool: &folderTool{}, done: make(chan error, 1)}
	effort := filepath.Join(f.dir, "efforts", "big-change")
	if err := os.MkdirAll(effort, 0o755); err != nil {
		t.Fatal(err)
	}
	for _, n := range []string{"spec.md", "plan.md"} {
		if err := os.WriteFile(filepath.Join(effort, n), []byte("# "+n+"\n"), 0o644); err != nil {
			t.Fatal(err)
		}
	}
	if git {
		testGit(t, f.dir, "init", "-b", "main")
		testGit(t, f.dir, "config", "user.name", "Test")
		testGit(t, f.dir, "config", "user.email", "test@example.com")
		testGit(t, f.dir, "commit", "--allow-empty", "-m", "base")
	}
	f.srv, f.store = newServerWithStore(t, f.db)
	t.Cleanup(func() { _ = f.srv.Shutdown() })
	caps := capabilities.NewRegistry(capabilities.Services{Autonomy: f.store, EnterProfile: f.srv.setSessionProfile})
	builtins.Register(caps)
	reg := agentadapter.BuildAgentRegistry(caps, builtins.AgentAliases(), builtins.CapabilitySynonyms())
	reg.MustRegister(f.tool)
	f.srv.SetToolRegistry(reg)
	f.srv.SetPermissions(agent.NewStaticPermissionStore(agent.ModePermissive), agent.NewPendingDecisions())
	f.provider = &twoChatProvider{
		parent: [][]llm.Block{
			toolCall("approve", "request_plan_approval", planArgs),
			toolCall("execute", "request_autonomous_execution", execArgs),
		},
		child: [][]llm.Block{
			toolCall("work", "folder_work", `{}`),
			toolCall("exit", "request_autonomous_exit", `{"summary":"done","verification":"ran"}`),
			say("child finished"),
		},
	}
	f.srv.SetCloudLLMProvider(f.provider)
	f.send("go")
	return f
}

func (f *newChatFixture) send(input string) {
	f.stream = &syncStream{ctx: f.t.Context()}
	stream := f.stream
	go func() {
		f.done <- f.srv.streamProcessRequestWithToolLoop(&proto.ProcessRequestRequest{
			Input: input, ConversationId: "parent", WorkDir: f.dir, DebugMode: true}, stream)
	}()
}

func (f *newChatFixture) until(what string, ok func() bool) {
	f.t.Helper()
	for deadline := time.Now().Add(20 * time.Second); !ok(); time.Sleep(5 * time.Millisecond) {
		if time.Now().After(deadline) {
			f.t.Fatalf("timed out waiting for %s", what)
		}
	}
}

func (f *newChatFixture) ownerPrompt(tool string) (found *proto.PermissionRequired) {
	f.t.Helper()
	f.until("prompt "+tool, func() bool {
		for _, m := range f.stream.snapshot() {
			if p := m.GetPermissionRequired(); p.GetToolUseId() == tool {
				found = p
			}
		}
		return found != nil
	})
	return found
}

func (f *newChatFixture) allow(conv, tool string) {
	f.t.Helper()
	f.until("prompt "+tool+" in "+conv, func() bool {
		r, err := f.srv.AllowToolCall(f.t.Context(), &proto.AllowToolCallRequest{ConversationId: conv, ToolUseId: tool})
		return err == nil && r.GetOk()
	})
}

func (f *newChatFixture) offered() *proto.PermissionRequired {
	f.t.Helper()
	f.allow("parent", "approve")
	return f.ownerPrompt("execute")
}

func (f *newChatFixture) finishParent() {
	f.t.Helper()
	select {
	case err := <-f.done:
		if err != nil {
			f.t.Fatal(err)
		}
	case <-time.After(20 * time.Second):
		f.t.Fatal("approving chat never finished its turn")
	}
}

func (f *newChatFixture) chats() int {
	f.t.Helper()
	db, err := sql.Open("sqlite", f.db)
	if err != nil {
		f.t.Fatal(err)
	}
	defer db.Close()
	var n int
	if err := db.QueryRow(`SELECT count(*) FROM conversations`).Scan(&n); err != nil {
		f.t.Fatal(err)
	}
	return n
}

// conv is the approving chat: "ordinary" on a chat-bound host.
func (f *newChatFixture) conv() string {
	if f.srv.coexistence != nil {
		return "ordinary"
	}
	return "parent"
}

func (f *newChatFixture) parentNotExecuting() {
	f.t.Helper()
	if _, err := f.store.GetActiveAutonomyRun(context.Background(), f.conv()); err != sql.ErrNoRows {
		f.t.Fatalf("approving chat has an active run: %v", err)
	}
	if got := f.srv.profileBroker.ActiveName(f.conv()); got == autonomyProfileName {
		f.t.Fatal("approving chat entered autonomous mode")
	}
}

func acceptance(p *proto.PermissionRequired) *proto.ExecuteInNewChatRequest {
	return &proto.ExecuteInNewChatRequest{ConversationId: "parent", ToolUseId: p.ToolUseId, InputRequestId: p.InputRequestId,
		DecisionProof: p.DecisionProof, Destination: p.GetNewChatOffer().GetDestination()}
}

func TestExecuteInNewChatRunsInManagedWorktree(t *testing.T) {
	f := startOwnedProjectFixture(t, true)
	p := f.offeredOwned()
	offer := p.GetNewChatOffer()
	if offer == nil {
		t.Fatal("no offer")
	}
	head := testGit(t, f.dir, "rev-parse", "HEAD")
	if offer.Destination != proto.NewChatDestinationKind_NEW_CHAT_DESTINATION_KIND_MANAGED_WORKTREE || offer.Commit != head ||
		offer.WorkDir != f.dir+"-big-change" || offer.Branch != "feat/big-change" || offer.Title != "Big change" {
		t.Fatalf("offer = %v", offer)
	}
	if _, err := os.Stat(offer.WorkDir); !os.IsNotExist(err) {
		t.Fatal("offering created the folder")
	}
	for _, seen := range f.srv.pendingPrompts.snapshot(f.owner.Conversation) {
		if seen.NewChatOffer != nil {
			t.Fatal("offer leaked to observers")
		}
	}
	// Concurrent repeats: exactly one may win.
	const tries = 8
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
		if r := <-replies; r.GetOk() {
			if won != nil {
				t.Fatal("two chats started")
			}
			won = r
		}
	}
	if won == nil {
		t.Fatal("no chat started")
	}
	child := won.NewConversationId

	// The child is stopped at its own gate: approval did not carry over.
	f.until("child gate", func() bool { return len(f.srv.pendingPrompts.snapshot(child)) == 1 })
	if len(f.tool.seen()) != 0 {
		t.Fatal("child tool ran without approval")
	}
	// Meanwhile the approving chat ends its turn and takes another.
	f.finishParent()
	f.parentNotExecuting()
	parentTurns, err := f.store.GetTurns(context.Background(), f.owner.Conversation)
	if err != nil {
		t.Fatal(err)
	}
	var outcome []llm.Block
	if err := json.Unmarshal([]byte(parentTurns[len(parentTurns)-1].BlocksJSON), &outcome); err != nil {
		t.Fatal(err)
	}
	if len(outcome) != 1 || outcome[0].IsError || !strings.Contains(outcome[0].Content, child) {
		t.Fatalf("recorded outcome = %+v", outcome)
	}
	f.provider.mu.Lock()
	f.provider.parent = [][]llm.Block{say("still here")}
	f.provider.mu.Unlock()
	f.sendOwned("hello")
	f.finishParent()
	if n := len(f.srv.pendingPrompts.snapshot(child)); n != 1 {
		t.Fatalf("approving chat disturbed the child: %d prompts", n)
	}

	f.allowOwned(child, "work")
	f.allowOwned(child, "exit")
	f.until("child completion", func() bool {
		turns, _ := f.store.GetTurns(context.Background(), child)
		return len(turns) > 0 && turns[len(turns)-1].Content == "child finished"
	})
	if dirs := f.tool.seen(); len(dirs) != 1 || dirs[0] != offer.WorkDir {
		t.Fatalf("child worked in %v", dirs)
	}
	for _, want := range []string{"plan.md", "spec.md", "ship it", offer.WorkDir, head} {
		if !strings.Contains(f.provider.childInput, want) {
			t.Errorf("kickoff lacks %q", want)
		}
	}
	info, err := f.store.Get(context.Background(), child)
	if err != nil {
		t.Fatal(err)
	}
	if info.Kind != "main" || info.ParentID != "" || info.PrecursorID != f.owner.Conversation || info.Title != "Big change" ||
		info.ProjectDir != f.dir || info.DevWorkDir != offer.WorkDir || hostTurnDir(info) != offer.WorkDir {
		t.Fatalf("child = %+v", info)
	}
	if testGit(t, offer.WorkDir, "rev-parse", "HEAD") != head || testGit(t, f.dir, "branch", "--show-current") != "main" {
		t.Fatal("wrong checkout")
	}
	if n := f.chats(); n != 2 {
		t.Fatalf("conversations = %d", n)
	}
}

func TestExecuteInNewChatSharedFolderWithoutGit(t *testing.T) {
	f := startOwnedProjectFixture(t, false)
	p := f.offeredOwned()
	offer := p.GetNewChatOffer()
	if offer.GetDestination() != proto.NewChatDestinationKind_NEW_CHAT_DESTINATION_KIND_SHARED_FOLDER || offer.WorkDir != f.dir || offer.Branch != "" || offer.Commit != "" {
		t.Fatalf("offer = %v", offer)
	}
	r, err := f.srv.ExecuteInNewChat(f.ctx, f.accept(p))
	if err != nil || !r.Ok {
		t.Fatalf("%v %v", r, err)
	}
	f.finishParent()
	f.allowOwned(r.NewConversationId, "work")
	f.allowOwned(r.NewConversationId, "exit")
	if dirs := f.tool.seen(); len(dirs) != 1 || dirs[0] != f.dir {
		t.Fatalf("worked in %v", dirs)
	}
}

// A project that gains a Git repository after the offer must not be shared.
func TestExecuteInNewChatSharedFolderRechecked(t *testing.T) {
	f := startOwnedProjectFixture(t, false)
	p := f.offeredOwned()
	testGit(t, f.dir, "init")
	r, err := f.srv.ExecuteInNewChat(f.ctx, f.accept(p))
	if err != nil || r.Ok || r.Error == "" {
		t.Fatalf("%v %v", r, err)
	}
	f.finishParent()
	f.parentNotExecuting()
	if n := f.chats(); n != 1 {
		t.Fatalf("conversations = %d", n)
	}
}

func TestExecuteInNewChatRejectsMismatchThenAllowsInPlace(t *testing.T) {
	f := startOwnedProjectFixture(t, true)
	p := f.offeredOwned()
	for name, change := range map[string]func(*proto.ExecuteInNewChatRequest){
		"chat":        func(r *proto.ExecuteInNewChatRequest) { r.ConversationId = "other" },
		"tool":        func(r *proto.ExecuteInNewChatRequest) { r.ToolUseId = "other" },
		"request":     func(r *proto.ExecuteInNewChatRequest) { r.InputRequestId = "other" },
		"destination": func(r *proto.ExecuteInNewChatRequest) { r.Destination = 2 },
		"unspecified": func(r *proto.ExecuteInNewChatRequest) { r.Destination = 0 },
	} {
		req := f.accept(p)
		change(req)
		if r, err := f.srv.ExecuteInNewChat(f.ctx, req); err == nil {
			t.Errorf("%s accepted: %v", name, r)
		}
	}
	// An older client's ordinary approval keeps its original meaning.
	f.provider.mu.Lock()
	f.provider.parent = [][]llm.Block{toolCall("exit", "request_autonomous_exit", `{"summary":"s","verification":"v"}`), say("done")}
	f.provider.mu.Unlock()
	yes := true
	d, err := f.srv.DecideToolPrompt(f.ctx, &proto.DecideToolPromptRequest{ConversationId: f.owner.Conversation, ToolUseId: p.ToolUseId, InputRequestId: p.InputRequestId, DecisionProof: p.DecisionProof, Allow: &yes})
	if err != nil || !d.Ok {
		t.Fatalf("%v %v", d, err)
	}
	if _, err := f.srv.ExecuteInNewChat(f.ctx, f.accept(p)); status.Code(err) != codes.FailedPrecondition {
		t.Fatalf("spent proof: %v", err)
	}
	f.allowOwned(f.owner.Conversation, "exit")
	f.finishParent()
	if runs, _ := f.store.ListAutonomyRuns(context.Background(), f.owner.Conversation); len(runs) != 1 {
		t.Fatalf("runs = %d", len(runs))
	}
	if n := f.chats(); n != 1 {
		t.Fatalf("conversations = %d", n)
	}
}

func TestExecuteInNewChatWorktreeFailureLeavesOthersWorkAlone(t *testing.T) {
	f := startOwnedProjectFixture(t, true)
	p := f.offeredOwned()
	dir := p.GetNewChatOffer().GetWorkDir()
	if err := os.Mkdir(dir, 0o755); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(dir, "mine"), nil, 0o644); err != nil {
		t.Fatal(err)
	}
	r, err := f.srv.ExecuteInNewChat(f.ctx, f.accept(p))
	if err != nil || r.Ok || r.Error == "" || r.NewConversationId != "" || r.RetainedPath != "" || strings.Contains(r.Error, dir) {
		t.Fatalf("%v %v", r, err)
	}
	if _, err := os.Stat(filepath.Join(dir, "mine")); err != nil {
		t.Fatal(err)
	}
	if out := testGit(t, f.dir, "branch", "--list", "feat/*"); out != "" {
		t.Fatalf("branch left behind: %s", out)
	}
	if _, err := f.srv.ExecuteInNewChat(f.ctx, f.accept(p)); status.Code(err) != codes.FailedPrecondition {
		t.Fatalf("replay after failure: %v", err)
	}
	f.finishParent()
	f.parentNotExecuting()
	if n := f.chats(); n != 1 {
		t.Fatalf("conversations = %d", n)
	}
}

func TestExecuteInNewChatStoreFailureRemovesWorktree(t *testing.T) {
	f := startOwnedProjectFixture(t, true)
	p := f.offeredOwned()
	db, err := sql.Open("sqlite", f.db)
	if err != nil {
		t.Fatal(err)
	}
	if _, err := db.Exec(`CREATE TRIGGER refuse BEFORE INSERT ON autonomy_runs BEGIN SELECT RAISE(ABORT, 'refused'); END`); err != nil {
		t.Fatal(err)
	}
	db.Close()
	r, err := f.srv.ExecuteInNewChat(f.ctx, f.accept(p))
	if err != nil || r.Ok || r.Error == "" || r.RetainedPath != "" {
		t.Fatalf("%v %v", r, err)
	}
	f.finishParent()
	if _, err := os.Stat(p.GetNewChatOffer().GetWorkDir()); !os.IsNotExist(err) {
		t.Fatalf("worktree kept: %v", err)
	}
	if out := testGit(t, f.dir, "branch", "--list", "feat/*"); out != "" {
		t.Fatalf("branch left behind: %s", out)
	}
	if n := f.chats(); n != 1 {
		t.Fatalf("conversations = %d", n)
	}
}

func TestNewChatOfferRequiresTheApprovedPlan(t *testing.T) {
	f := startOwnedProjectFixture(t, true)
	f.offeredOwned()
	ctx := t.Context()
	offer := func(tool, args string) bool {
		return f.srv.offerNewChat(ctx, f.owner.Conversation, tool, json.RawMessage(args), f.dir) != nil
	}
	if !offer("request_autonomous_execution", execArgs) {
		t.Fatal("control: offer expected")
	}
	if offer("suggest_autonomous", execArgs) || offer("request_autonomous_execution", `{"goal":"g"}`) ||
		offer("request_autonomous_execution", `{"goal":"g","effort":"efforts/other"}`) {
		t.Fatal("offered without the approved plan")
	}
	if f.srv.offerNewChat(ctx, "unknown", "request_autonomous_execution", json.RawMessage(execArgs), f.dir) != nil {
		t.Fatal("offered in a chat with no approval")
	}
	plan := filepath.Join(f.dir, "efforts", "big-change", "plan.md")
	if err := os.WriteFile(plan, []byte("changed"), 0o644); err != nil {
		t.Fatal(err)
	}
	if offer("request_autonomous_execution", execArgs) {
		t.Fatal("offered an edited plan")
	}
	// Damaged Git must withhold the offer, never become a shared folder.
	testGit(t, f.dir, "checkout", "--", ".")
	if err := os.Rename(filepath.Join(f.dir, ".git", "HEAD"), filepath.Join(f.dir, ".git", "HEAD.bak")); err != nil {
		t.Fatal(err)
	}
	if offer("request_autonomous_execution", execArgs) {
		t.Fatal("offered with damaged Git")
	}
}

func TestLatestApprovedPlanIgnoresImitations(t *testing.T) {
	turn := func(role string, blocks ...llm.Block) conversation.Turn {
		data, _ := json.Marshal(blocks)
		return conversation.Turn{Role: role, BlocksJSON: string(data)}
	}
	call := toolCall("a", "request_plan_approval", planArgs)[0]
	record := "Approved plan commit: " + strings.Repeat("a", 40)
	for name, turns := range map[string][]conversation.Turn{
		"prose":       {turn("assistant", say(record)...)},
		"other tool":  {turn("assistant", toolCall("a", "Read", planArgs)...), turn("user", llm.Block{Type: llm.BlockToolResult, ToolUseRef: "a", Content: record})},
		"error":       {turn("assistant", call), turn("user", llm.Block{Type: llm.BlockToolResult, ToolUseRef: "a", Content: record, IsError: true})},
		"in summary":  {turn("assistant", call), turn("user", llm.Block{Type: llm.BlockToolResult, ToolUseRef: "a", Content: "Plan approved.\nSummary: x\n" + record})},
		"no approval": nil,
	} {
		if p, ok := latestApprovedPlan(turns); ok {
			t.Errorf("%s: %+v", name, p)
		}
	}
}

// An older server has no such method, which is what makes the choice fail
// closed instead of approving in place.
func TestExecuteInNewChatUnimplementedOnOlderServer(t *testing.T) {
	if _, err := (proto.UnimplementedAgentServer{}).ExecuteInNewChat(t.Context(), nil); status.Code(err) != codes.Unimplemented {
		t.Fatal(err)
	}
}

// Shutdown joins a chat that is waiting at a gate, and refuses new ones.
func TestExecuteInNewChatShutdown(t *testing.T) {
	f := startOwnedProjectFixture(t, false)
	p := f.offeredOwned()
	r, err := f.srv.ExecuteInNewChat(f.ctx, f.accept(p))
	if err != nil || !r.Ok {
		t.Fatalf("%v %v", r, err)
	}
	f.finishParent()
	f.until("child gate", func() bool { return len(f.srv.pendingPrompts.snapshot(r.NewConversationId)) == 1 })
	stopped := make(chan error, 1)
	go func() { stopped <- f.srv.Shutdown() }()
	select {
	case err := <-stopped:
		if err != nil {
			t.Fatal(err)
		}
	case <-time.After(20 * time.Second):
		t.Fatal("shutdown did not join the new chat")
	}
	if len(f.tool.seen()) != 0 {
		t.Fatal("tool ran during shutdown")
	}
	if _, ok := f.srv.newChats.begin(); ok {
		t.Fatal("admitted after shutdown")
	}
}
