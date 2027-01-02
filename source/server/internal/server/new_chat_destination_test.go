package server

import (
	"context"
	"encoding/json"
	"strings"
	"testing"

	"cercano/source/server/internal/llm"
	"cercano/source/server/pkg/proto"
)

const newChatExecArgs = `{"effort":"efforts/big-change","goal":"ship it","done_when":["tests pass"],"destination":"new_chat"}`

// requestNewChat makes the approving chat's execution call ask for a new chat.
// The call is only consumed after the approval prompt, so this cannot race.
func (f *newChatFixture) requestNewChat() {
	f.provider.mu.Lock()
	defer f.provider.mu.Unlock()
	f.provider.parent = [][]llm.Block{
		toolCall("approve", "request_plan_approval", planArgs),
		toolCall("execute", "request_autonomous_execution", newChatExecArgs),
		say("parent continued"),
	}
}

func (f *newChatFixture) executeResult() llm.Block {
	f.t.Helper()
	turns, err := f.store.GetTurns(context.Background(), f.conv())
	if err != nil {
		f.t.Fatal(err)
	}
	for i := len(turns) - 1; i >= 0; i-- {
		var blocks []llm.Block
		_ = json.Unmarshal([]byte(turns[i].BlocksJSON), &blocks)
		for _, b := range blocks {
			if b.Type == llm.BlockToolResult && b.ToolUseRef == "execute" {
				return b
			}
		}
	}
	f.t.Fatal("no recorded result for the execution request")
	return llm.Block{}
}

func (f *newChatFixture) noRuns() {
	f.t.Helper()
	f.parentNotExecuting()
	if runs, _ := f.store.ListAutonomyRuns(context.Background(), f.conv()); len(runs) != 0 {
		f.t.Fatalf("runs = %d", len(runs))
	}
	if n := f.chats(); n != 1 {
		f.t.Fatalf("conversations = %d", n)
	}
}

func wantRefusal(t *testing.T, b llm.Block, wants ...string) {
	t.Helper()
	if !b.IsError {
		t.Errorf("refusal recorded as success: %q", b.Content)
	}
	for _, want := range append([]string{"new chat", "Nothing is executing", "dispatch"}, wants...) {
		if !strings.Contains(b.Content, want) {
			t.Errorf("refusal lacks %q: %q", want, b.Content)
		}
	}
}

// A host that cannot start a new chat refuses with a reason instead of
// prompting for an approval it could only honor in place.
func TestRequestedNewChatUnavailableFailsClosed(t *testing.T) {
	f := startNewChatFixture(t, true)
	f.requestNewChat()
	f.allow("parent", "approve")
	f.finishParent()
	for _, m := range f.stream.snapshot() {
		if m.GetPermissionRequired().GetToolUseId() == "execute" {
			t.Fatal("prompted for an execution that can only run in place")
		}
	}
	wantRefusal(t, f.executeResult(), "cannot start")
	f.noRuns()
}

// Allow on a new-chat request must not start the run in this chat.
func TestRequestedNewChatAllowInPlaceRefused(t *testing.T) {
	f := startOwnedProjectFixture(t, true)
	f.requestNewChat()
	p := f.offeredOwned()
	if p.GetNewChatOffer() == nil {
		t.Fatal("no offer for a requested new chat")
	}
	yes := true
	d, err := f.srv.DecideToolPrompt(f.ctx, &proto.DecideToolPromptRequest{ConversationId: f.owner.Conversation, ToolUseId: p.ToolUseId,
		InputRequestId: p.InputRequestId, DecisionProof: p.DecisionProof, Allow: &yes})
	if err != nil || !d.GetOk() {
		t.Fatalf("%v %v", d, err)
	}
	f.finishParent()
	wantRefusal(t, f.executeResult(), "Execute in new chat")
	f.noRuns()
}

func TestRequestedNewChatDeniedFailsClosed(t *testing.T) {
	f := startOwnedProjectFixture(t, true)
	f.requestNewChat()
	p := f.offeredOwned()
	no := false
	d, err := f.srv.DecideToolPrompt(f.ctx, &proto.DecideToolPromptRequest{ConversationId: f.owner.Conversation, ToolUseId: p.ToolUseId,
		InputRequestId: p.InputRequestId, DecisionProof: p.DecisionProof, Allow: &no})
	if err != nil || !d.GetOk() {
		t.Fatalf("%v %v", d, err)
	}
	f.finishParent()
	wantRefusal(t, f.executeResult(), "declined")
	f.noRuns()
}

// Choosing the offered new chat still works with the preference set.
func TestRequestedNewChatAcceptedRunsInNewChat(t *testing.T) {
	f := startOwnedProjectFixture(t, false)
	f.requestNewChat()
	r, err := f.srv.ExecuteInNewChat(f.ctx, f.accept(f.offeredOwned()))
	if err != nil || !r.GetOk() {
		t.Fatalf("%v %v", r, err)
	}
	f.finishParent()
	f.parentNotExecuting()
	if b := f.executeResult(); b.IsError || !strings.Contains(b.Content, r.NewConversationId) {
		t.Fatalf("outcome = %+v", b)
	}
	f.allowOwned(r.NewConversationId, "work")
	f.allowOwned(r.NewConversationId, "exit")
	f.until("finish", func() bool { return !f.srv.newChats.busy() })
}
