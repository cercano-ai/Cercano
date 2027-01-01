package server

import (
	"context"
	"database/sql"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"testing"
	"time"

	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/dispatch"
	toolssvc "cercano/source/server/internal/hostsvc/tools"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/llm"
	"cercano/source/server/pkg/config"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
)

const (
	stashArgs    = `{"cmd":["git","stash","push","--include-untracked"]}`
	outerTask    = "outer helper"
	innerTask    = "inner helper"
	launchHelper = `{"task":"outer helper","tools":["dispatch","RunCommand"]}`
)

// nestedProvider scripts chats by their first message, so an execution chat and
// two levels of delegated helpers can run together. Unscripted replies end a turn.
type nestedProvider struct {
	mu      sync.Mutex
	scripts map[string][][]llm.Block
	results map[string][]string // tool results each chat was given
}

func (p *nestedProvider) Name() string                         { return "nested" }
func (p *nestedProvider) Capabilities() inference.Capabilities { return inferenceCapabilities() }
func (p *nestedProvider) Chat(context.Context, llm.ChatRequest) (llm.ChatResponse, error) {
	return llm.ChatResponse{}, &scriptExhaustedErr{}
}
func (p *nestedProvider) StreamChat(_ context.Context, req llm.ChatRequest) (llm.StreamReader, error) {
	p.mu.Lock()
	defer p.mu.Unlock()
	key := req.Messages[0].Blocks[0].Text
	if strings.HasPrefix(key, "<host:execute-approved-plan/>") {
		key = "execution"
	}
	var results []string
	for _, m := range req.Messages {
		for _, b := range m.Blocks {
			if b.Type == llm.BlockToolResult {
				results = append(results, b.Content)
			}
		}
	}
	p.results[key] = results
	blocks := say("done")
	if q := p.scripts[key]; len(q) != 0 {
		blocks, p.scripts[key] = q[0], q[1:]
	}
	return &scriptedStream{events: blocksToEvents(blocks)}, nil
}
func (p *nestedProvider) seen(key string) string {
	p.mu.Lock()
	defer p.mu.Unlock()
	return strings.Join(p.results[key], "\n")
}

type nestedFixture struct {
	*ownedNewChatFixture
	nested *nestedProvider
	child  string // the execution chat
	folder string
	bound  context.Context // the execution chat's attached terminal
	detach func()
}

// startNestedFixture accepts a plan, then lets the execution chat delegate to a
// helper that delegates again. The inner helper runs git stash, which always
// needs a person, inside its RunCommand grant.
func startNestedFixture(t *testing.T) *nestedFixture {
	t.Helper()
	f := startOwnedNewChatFixture(t)
	p := &nestedProvider{results: map[string][]string{}, scripts: map[string][][]llm.Block{
		"execution": {toolCall("launch", "dispatch", launchHelper), say("delegated")},
		outerTask:   {toolCall("call_0", "dispatch", `{"task":"inner helper","tools":["RunCommand"]}`)},
		innerTask:   {toolCall("call_0", "RunCommand", stashArgs)},
	}}
	n := &nestedFixture{ownedNewChatFixture: f, nested: p}
	offer := f.offeredOwned()
	engine := dispatch.NewEngine(func() inference.Tiers {
		return inference.Tiers{Open: p, Cloud: p, Destinations: map[config.Destination]inference.Candidate{
			config.DestinationSecondary: {Provider: p, Profile: "nested", IsCloud: true}}}
	}, nil)
	engine.SetDestinationModelFor(func(inference.Selection, config.Tier) string { return "nested-model" })
	f.srv.SetDispatchEngine(engine)
	f.srv.installDispatchAuthority(f.srv.toolSvc.(*toolssvc.Service))
	f.srv.InstallCapabilities()
	f.srv.SetCloudLLMProvider(p)
	r, err := f.srv.ExecuteInNewChat(f.ctx, f.accept(offer))
	if err != nil || !r.GetOk() {
		t.Fatalf("%v %v", r, err)
	}
	f.finishParent()
	n.child, n.folder = r.NewConversationId, r.Destination.WorkDir
	if err := os.WriteFile(filepath.Join(n.folder, "wip.txt"), []byte("unsaved"), 0o644); err != nil {
		t.Fatal(err)
	}
	n.attach()
	t.Cleanup(func() { n.detach() })
	if err := f.decide(n.bound, n.child, "launch"); err != nil {
		t.Fatal(err)
	}
	return n
}

func (n *nestedFixture) attach() {
	n.t.Helper()
	owner, ok := n.ownerOfChat(n.child)
	if !ok {
		n.t.Fatal("execution chat has no owner")
	}
	n.bound = foregroundBinding(n.t.Context(), owner)
	_, a, _, err := n.srv.BeginTerminalStream(n.bound, n.child, 0)
	if err != nil {
		n.t.Fatal(err)
	}
	n.detach = a.Detach
}

// open is what a client attached to conv is shown.
func (n *nestedFixture) open(conv string) []*proto.InputRequest {
	ch, stop := n.srv.inputRequests.subscribe(conv)
	defer stop()
	return (<-ch).Opened
}

func (n *nestedFixture) nestedRequest() *proto.InputRequest {
	n.t.Helper()
	var found *proto.InputRequest
	for deadline := time.Now().Add(10 * time.Second); found == nil; time.Sleep(5 * time.Millisecond) {
		for _, r := range n.open(n.child) {
			if strings.HasPrefix(r.Source, "Task ") && r.Kind == "permission" {
				found = r
			}
		}
		if found == nil && time.Now().After(deadline) {
			n.t.Fatalf("no request reached the execution chat; saved helper turns:\n%s", n.helperTurns())
		}
	}
	return found
}

// helperTurns reads what the execution chat's helpers saved, at any depth.
func (n *nestedFixture) helperTurns() string {
	db, err := sql.Open("sqlite", n.db)
	if err != nil {
		n.t.Fatal(err)
	}
	defer db.Close()
	rows, err := db.Query(`SELECT id FROM conversations WHERE kind = 'subagent'`)
	if err != nil {
		n.t.Fatal(err)
	}
	var ids []string
	for rows.Next() {
		var id string
		if err := rows.Scan(&id); err != nil {
			n.t.Fatal(err)
		}
		ids = append(ids, id)
	}
	rows.Close()
	var out strings.Builder
	for _, id := range ids {
		turns, _ := n.store.GetTurns(context.Background(), id)
		for _, turn := range turns {
			fmt.Fprintf(&out, "%s %s: %s %s\n", id, turn.Role, turn.Content, turn.BlocksJSON)
		}
	}
	tasks, _ := n.store.(conversation.TaskStore).ListTasks(context.Background(), n.child, 10)
	for _, task := range tasks {
		fmt.Fprintf(&out, "task %s %s %s %s\n", task.ID, task.Status, task.Error, task.ResultJSON)
	}
	return out.String()
}

func (n *nestedFixture) stashes() int {
	return len(strings.Fields(testGit(n.t, n.folder, "stash", "list", "--format=%H")))
}

func answer(r *proto.InputRequest, allow bool) *proto.DecideToolPromptRequest {
	return &proto.DecideToolPromptRequest{ConversationId: r.DecisionConversationId, ToolUseId: r.Permission.GetToolUseId(),
		InputRequestId: r.Id, Allow: &allow}
}

func TestNestedConfirmationReachesTheExecutionChatOwner(t *testing.T) {
	n := startNestedFixture(t)
	r := n.nestedRequest()
	if r.DecisionConversationId != n.child || r.Permission.GetArgsJson() != stashArgs {
		t.Fatalf("request = %v", r)
	}
	if got := n.open(n.owner.Conversation); len(got) != 0 {
		t.Fatalf("approving chat was asked: %v", got)
	}
	if n.stashes() != 0 {
		t.Fatal("ran before an answer")
	}

	// Nobody but the attached owner of this execution chat may answer.
	stale, _ := n.ownerOfChat(n.child)
	stale.Epoch = "stale"
	origin := answer(r, true)
	origin.ConversationId = r.OriginConversationId
	for name, try := range map[string]struct {
		ctx context.Context
		req *proto.DecideToolPromptRequest
	}{
		"unbound":         {t.Context(), answer(r, true)},
		"approving chat":  {n.ctx, answer(r, true)},
		"stale owner":     {foregroundBinding(t.Context(), stale), answer(r, true)},
		"helper identity": {n.bound, origin},
	} {
		if got, err := n.srv.DecideToolPrompt(try.ctx, try.req); err == nil && got.GetOk() {
			t.Errorf("%s answered", name)
		}
	}
	other := answer(r, true)
	other.InputRequestId += "x"
	if got, err := n.srv.DecideToolPrompt(n.bound, other); err == nil && got.GetOk() {
		t.Error("another request's answer was accepted")
	}

	// A disconnected owner leaves it pending; the same owner answers after reconnecting.
	n.detach()
	if got, err := n.srv.DecideToolPrompt(n.bound, answer(r, true)); err == nil && got.GetOk() {
		t.Error("answered without an attached terminal")
	}
	time.Sleep(100 * time.Millisecond)
	if n.stashes() != 0 {
		t.Fatal("disconnecting approved the request")
	}
	n.attach()
	if again := n.nestedRequest(); again.Id != r.Id {
		t.Fatalf("request changed across reconnect: %s, %s", r.Id, again.Id)
	}

	const tries = 6
	won := make(chan bool, tries)
	for range tries {
		go func() {
			got, err := n.srv.DecideToolPrompt(n.bound, answer(r, true))
			won <- err == nil && got.GetOk()
		}()
	}
	wins := 0
	for range tries {
		if <-won {
			wins++
		}
	}
	if wins != 1 {
		t.Fatalf("%d answers accepted", wins)
	}
	n.until("stash", func() bool { return n.stashes() == 1 })
	n.until("request closed", func() bool { return len(n.open(n.child)) == 0 })
	time.Sleep(100 * time.Millisecond)
	if n.stashes() != 1 {
		t.Fatal("ran more than once")
	}
}

func TestNestedConfirmationDeniedDoesNotRun(t *testing.T) {
	n := startNestedFixture(t)
	r := n.nestedRequest()
	if got, err := n.srv.DecideToolPrompt(n.bound, answer(r, false)); err != nil || !got.GetOk() {
		t.Fatalf("%v %v", got, err)
	}
	if got, err := n.srv.DecideToolPrompt(n.bound, answer(r, true)); err == nil && got.GetOk() {
		t.Fatal("a denial was reversed")
	}
	n.until("helpers to finish", func() bool {
		var active int
		tasks, _ := n.store.(conversation.TaskStore).ListTasks(context.Background(), n.child, 10)
		for _, task := range tasks {
			if task.Status == "running" || task.Status == "queued" {
				active++
			}
		}
		return len(tasks) == 1 && active == 0
	})
	if n.stashes() != 0 {
		t.Fatal("denied command ran")
	}
}

// Closing must not strand a helper's question behind a chat no client can open.
func TestNestedConfirmationKeepsItsChatAnswerable(t *testing.T) {
	n := startNestedFixture(t)
	r := n.nestedRequest()
	owner, _ := n.ownerOfChat(n.child)
	n.until("the chat's own reply to end", func() bool {
		n.srv.newChats.mu.Lock()
		defer n.srv.newChats.mu.Unlock()
		return !n.srv.newChats.owned[owner]
	})
	l, terminal := n.srv.coexistence, "terminal"
	l.mu.Lock()
	_, err := n.srv.relinquishLocked(t.Context(), owner, nil, &terminal, nil)
	l.mu.Unlock()
	if status.Code(err) != codes.FailedPrecondition {
		t.Fatalf("release = %v", err)
	}
	if got, err := n.srv.DecideToolPrompt(n.bound, answer(r, false)); err != nil || !got.GetOk() {
		t.Fatalf("%v %v", got, err)
	}
}

func TestNestedConfirmationEndsWithTheHost(t *testing.T) {
	n := startNestedFixture(t)
	n.nestedRequest()
	stopped := make(chan struct{})
	go func() { _ = n.srv.Shutdown(); close(stopped) }()
	select {
	case <-stopped:
	case <-time.After(20 * time.Second):
		t.Fatal("shutdown did not join the waiting helper")
	}
	if n.stashes() != 0 {
		t.Fatal("shutdown approved the request")
	}
}

// Helpers of any other chat keep the existing outright denial.
func TestNestedConfirmationOutsideExecutionChatsStaysDenied(t *testing.T) {
	f := startOwnedNewChatFixture(t)
	f.offeredOwned()
	ctx, finish, err := f.srv.beginPreparedDispatch(WithPreparedTaskOwnership(f.ctx, f.owner, f.srv.coexistence.owners[f.owner.Conversation]), f.owner.Conversation, "helper")
	if err != nil {
		t.Fatal(err)
	}
	defer finish(nil)
	if err := f.store.EnsureSubagentConversation(ctx, "helper", f.owner.Conversation, f.dir, "", nil); err != nil {
		t.Fatal(err)
	}
	if f.srv.nestedPermission(ctx, "helper", f.dir) != nil {
		t.Fatal("ordinary chat's helper can ask")
	}
}

func TestNewChatNeedsAChatBoundHost(t *testing.T) {
	f := startNewChatFixture(t, true)
	p := f.offered()
	if p.GetNewChatOffer() != nil {
		t.Error("unbound host made an offer")
	}
	// A stale or older client may still ask, even with a real proof and a live plan.
	plan := &newChatPlan{source: "parent", offer: &proto.ExecuteInNewChatOffer{Destination: 1}}
	defer f.srv.newChats.publish(p.InputRequestId, plan)()
	req := acceptance(p)
	req.Destination = 1
	if r, err := f.srv.ExecuteInNewChat(t.Context(), req); status.Code(err) != codes.FailedPrecondition {
		t.Fatalf("accepted: %v %v", r, err)
	}
	if n := f.chats(); n != 1 {
		t.Fatalf("conversations = %d", n)
	}
	// The refusal did not consume the prompt: it can still be declined.
	no := false
	d, err := f.srv.DecideToolPrompt(t.Context(), &proto.DecideToolPromptRequest{ConversationId: "parent", ToolUseId: p.ToolUseId,
		InputRequestId: p.InputRequestId, DecisionProof: p.DecisionProof, Allow: &no})
	if err != nil || !d.GetOk() {
		t.Fatalf("%v %v", d, err)
	}
	f.finishParent()
	f.parentNotExecuting()
}

// A run left by an older agent stays readable on a host that cannot prove its
// owner, but nothing continues it. A finished one is an ordinary chat again.
func TestUnboundRunIsViewOnly(t *testing.T) {
	srv, store := newServerWithStore(t, filepath.Join(t.TempDir(), "c.db"))
	p := &nestedProvider{results: map[string][]string{}, scripts: map[string][][]llm.Block{}}
	srv.SetCloudLLMProvider(p)
	ctx, dir := t.Context(), t.TempDir()
	if err := store.EnsureConversation(ctx, "source", dir, ""); err != nil {
		t.Fatal(err)
	}
	run := conversation.AutonomyRun{RunID: "run", State: "running", BriefJSON: `{"goal":"g"}`}
	if err := store.(executionChatStore).CreateExecutionChat(ctx, conversation.ExecutionChat{ID: "old", SourceID: "source",
		Title: "Old", ProjectDir: dir, WorkDir: dir, Run: run}); err != nil {
		t.Fatal(err)
	}
	if err := store.Append(ctx, conversation.Turn{ConversationID: "old", Role: "system", Content: executionKickoff + "\nplan"}); err != nil {
		t.Fatal(err)
	}
	send := func(conv string) error {
		return srv.StreamProcessRequest(&proto.ProcessRequestRequest{Input: "continue", ConversationId: conv, WorkDir: dir}, &syncStream{ctx: ctx})
	}
	if err := send("old"); status.Code(err) != codes.FailedPrecondition {
		t.Fatalf("continued: %v", err)
	}
	if _, err := srv.ProcessRequest(ctx, &proto.ProcessRequestRequest{Input: "continue", ConversationId: "old"}); status.Code(err) != codes.FailedPrecondition {
		t.Fatalf("continued by the unary call: %v", err)
	}
	if turns, err := store.GetTurns(ctx, "old"); err != nil || len(turns) != 1 {
		t.Fatalf("history = %v %v", turns, err)
	}
	if err := send("source"); err != nil {
		t.Fatalf("other chats must work: %v", err)
	}
	active, err := store.GetActiveAutonomyRun(ctx, "old")
	if err != nil {
		t.Fatal(err)
	}
	active.State = "completed"
	if err := store.UpdateAutonomyRun(ctx, active); err != nil {
		t.Fatal(err)
	}
	if err := send("old"); err != nil {
		t.Fatalf("finished run: %v", err)
	}
}
