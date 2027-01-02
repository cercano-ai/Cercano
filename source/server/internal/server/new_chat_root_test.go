package server

import (
	"context"
	"encoding/json"
	"os"
	"path/filepath"
	"strings"
	"testing"

	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/llm"
	"cercano/source/server/pkg/proto"
)

const nestedPlanArgs = `{"effort":"efforts/big-change","summary":"s","project_root":"app"}`

// A Git project nested in the conversation folder, approved with an explicit
// project_root, runs in a worktree of that project while the chat stays filed
// under the conversation folder.
func TestExecuteInNewChatNestedGitProjectRoot(t *testing.T) {
	f := startOwnedRootFixture(t, true, "app", nestedPlanArgs)
	app := filepath.Join(f.dir, "app")
	p := f.offeredOwned()
	offer := p.GetNewChatOffer()
	head := testGit(t, app, "rev-parse", "HEAD")
	if offer.GetDestination() != proto.NewChatDestinationKind_NEW_CHAT_DESTINATION_KIND_MANAGED_WORKTREE || offer.Commit != head ||
		offer.WorkDir != app+"-big-change" {
		t.Fatalf("offer = %v", offer)
	}
	if files := testGit(t, app, "show", "--name-only", "--format=", "HEAD"); files != "efforts/big-change/plan.md\nefforts/big-change/spec.md" {
		t.Fatalf("approval committed %q", files)
	}
	r, err := f.srv.ExecuteInNewChat(f.ctx, f.accept(p))
	if err != nil || !r.Ok {
		t.Fatalf("%v %v", r, err)
	}
	f.finishParent()
	f.allowOwned(r.NewConversationId, "work")
	f.allowOwned(r.NewConversationId, "exit")
	if dirs := f.tool.seen(); len(dirs) != 1 || dirs[0] != offer.WorkDir {
		t.Fatalf("worked in %v", dirs)
	}
	if !strings.Contains(f.provider.childInput, filepath.Join(offer.WorkDir, "efforts", "big-change", "plan.md")) {
		t.Fatalf("kickoff = %s", f.provider.childInput)
	}
	info, err := f.store.Get(context.Background(), r.NewConversationId)
	if err != nil || info.ProjectDir != f.dir || info.DevWorkDir != offer.WorkDir {
		t.Fatalf("child = %+v %v", info, err)
	}
}

// Without Git the nested root is shared, and the root is rechecked before the
// chat is created.
func TestExecuteInNewChatNestedSharedRootRechecked(t *testing.T) {
	f := startOwnedRootFixture(t, false, "app", nestedPlanArgs)
	app := filepath.Join(f.dir, "app")
	p := f.offeredOwned()
	if offer := p.GetNewChatOffer(); offer.GetDestination() != proto.NewChatDestinationKind_NEW_CHAT_DESTINATION_KIND_SHARED_FOLDER || offer.WorkDir != app {
		t.Fatalf("offer = %v", offer)
	}
	// Swap the root for a symlink to an identical copy: never followed.
	moved := filepath.Join(filepath.Dir(f.dir), "moved")
	if err := os.Rename(app, moved); err != nil {
		t.Fatal(err)
	}
	if err := os.Symlink(moved, app); err != nil {
		t.Fatal(err)
	}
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

// In a parent folder with a nested Git project and no project_root, approval
// fails and nothing is offered.
func TestNewChatParentFolderWithoutRootOffersNothing(t *testing.T) {
	f := startOwnedRootFixture(t, true, "app", planArgs)
	app := filepath.Join(f.dir, "app")
	head := testGit(t, app, "rev-parse", "HEAD")
	if err := f.decide(f.ctx, f.owner.Conversation, "approve"); err != nil {
		t.Fatal(err)
	}
	// Whether or not the follow-up reaches a prompt, no offer may appear.
	f.provider.mu.Lock()
	f.provider.parent = [][]llm.Block{say("stopped")}
	f.provider.mu.Unlock()
	f.finishParent()
	for _, m := range f.stream.snapshot() {
		if o := m.GetPermissionRequired().GetNewChatOffer(); o != nil {
			t.Fatalf("offered %v", o)
		}
	}
	turns, err := f.store.GetTurns(context.Background(), f.owner.Conversation)
	if err != nil {
		t.Fatal(err)
	}
	failed := false
	for _, turn := range turns {
		var blocks []llm.Block
		_ = json.Unmarshal([]byte(turn.BlocksJSON), &blocks)
		for _, b := range blocks {
			if b.Type == llm.BlockToolResult && b.ToolUseRef == "approve" {
				failed = b.IsError && strings.Contains(b.Content, "project_root")
			}
		}
	}
	if !failed {
		t.Fatal("approval did not fail naming project_root")
	}
	if _, ok := latestApprovedPlan(turns); ok {
		t.Fatal("a failed approval was recorded")
	}
	if testGit(t, app, "rev-parse", "HEAD") != head {
		t.Fatal("approval committed in a guessed project")
	}
}

// Records written before project_root existed keep their meaning.
func TestLatestApprovedPlanLegacyRecord(t *testing.T) {
	const legacy = "Plan approved. Left planning mode; normal implementation tools are available. Before beginning implementation, call request_autonomous_execution with a concise autonomous run brief from the approved spec.md/plan.md. That single follow-up asks: \"Plan approved. Execute it autonomously with this run brief?\" If the user says yes, autonomous mode starts from that approval; if no, proceed step-by-step under the executing-plans protocol."
	commit := strings.Repeat("c", 40)
	call, _ := json.Marshal([]llm.Block{toolCall("a", "request_plan_approval", planArgs)[0]})
	result, _ := json.Marshal([]llm.Block{{Type: llm.BlockToolResult, ToolUseRef: "a", Content: legacy + "\nApproved plan commit: " + commit + "\nPlanning docs committed."}})
	p, ok := latestApprovedPlan([]conversation.Turn{
		{Role: string(llm.RoleAssistant), BlocksJSON: string(call)},
		{Role: string(llm.RoleUser), BlocksJSON: string(result)},
	})
	if !ok || p.Commit != commit || p.ProjectRoot != "." || p.EffortDir != "efforts/big-change" {
		t.Fatalf("%+v %v", p, ok)
	}
}
