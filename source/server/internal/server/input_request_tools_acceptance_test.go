package server

import (
	"context"
	"encoding/json"
	"strings"
	"testing"
	"time"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/dispatch"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/taskrun"
	"cercano/source/server/pkg/proto"
)

// Separate scripts let the main runner advance while the child waits for its
// next model response. Nothing intercepts tool execution or request state.
type inputAcceptanceModel struct {
	scriptedProvider
	responses chan []llm.Block
	// The detached child reports when it has consumed the real tool result
	// and can advance to its next model response without a human answer.
	questionRecorded chan string
	// Capture the system context of a later human turn, not of the original ask.
	laterTurnContext chan string
}

func (m *inputAcceptanceModel) StreamChat(ctx context.Context, req llm.ChatRequest) (llm.StreamReader, error) {
	// The host may deliver task completions as an independent turn. It must
	// not consume a response scripted for a human turn.
	if n := len(req.Messages); n > 0 {
		for _, block := range req.Messages[n-1].Blocks {
			if m.laterTurnContext != nil && block.Text == "The build logs were uploaded." {
				select {
				case m.laterTurnContext <- req.System:
				default:
				}
			}
			if m.questionRecorded != nil && block.Type == llm.BlockToolResult && block.ToolUseRef == "child-ask" {
				select {
				case m.questionRecorded <- block.Content:
				case <-ctx.Done():
					return nil, ctx.Err()
				}
			}
			if strings.HasPrefix(block.Text, "<host:task-completions>") {
				return &scriptedStream{events: blocksToEvents([]llm.Block{{Type: llm.BlockText, Text: "The delegated checks are complete."}})}, nil
			}
		}
	}
	select {
	case blocks := <-m.responses:
		return &scriptedStream{events: blocksToEvents(blocks)}, nil
	case <-ctx.Done():
		return nil, ctx.Err()
	}
}

func TestInputRequestAcceptanceWithRealTools(t *testing.T) {
	const main = "main"
	const release = "Which release should we test?"
	const window = "Which deployment window should we use?"
	ctx, cancel := context.WithTimeout(t.Context(), 15*time.Second)
	defer cancel()
	s, store := newServerWithStore(t)
	newModel := func() *inputAcceptanceModel {
		return &inputAcceptanceModel{scriptedProvider: scriptedProvider{caps: inferenceCapabilities()}, responses: make(chan []llm.Block, 4)}
	}
	mainModel, childModel := newModel(), newModel()
	mainModel.laterTurnContext = make(chan string, 1)
	childModel.questionRecorded = make(chan string, 1)
	s.SetCloudLLMProvider(mainModel)
	s.SetPermissions(agent.NewStaticPermissionStore(agent.ModePermissive), agent.NewPendingDecisions())
	s.InstallCapabilities()
	if err := store.EnsureConversation(ctx, main, t.TempDir(), "test-model"); err != nil {
		t.Fatal(err)
	}
	manager, err := taskrun.New(store.(conversation.TaskStore), func(ctx context.Context, spec dispatch.Spec) (dispatch.Result, error) {
		return s.runAgenticDispatch(ctx, spec, dispatch.Selection{Provider: childModel}, "test-model")
	}, nil)
	if err != nil {
		t.Fatal(err)
	}
	defer func() {
		cleanup, stop := context.WithTimeout(context.Background(), 5*time.Second)
		defer stop()
		if err := manager.Close(cleanup); err != nil {
			t.Error(err)
		}
	}()

	a, b := taskObserverClient(t, s), taskObserverClient(t, s)
	firstCtx, disconnect := context.WithCancel(ctx)
	defer disconnect()
	first := attachForInputAcceptance(t, firstCtx, a, main)
	second := attachForInputAcceptance(t, ctx, b, main)
	state := func(snapshot bool, closed string, opened ...*proto.InputRequest) *proto.InputRequestState {
		return &proto.InputRequestState{ConversationId: main, Snapshot: snapshot, ClosedId: closed, Opened: opened}
	}
	both := func(want *proto.InputRequestState) {
		t.Helper()
		expectInputAcceptanceState(t, ctx, first, want)
		expectInputAcceptanceState(t, ctx, second, want)
	}
	both(state(true, ""))
	tool := func(name, call string, args map[string]string) []llm.Block {
		raw, err := json.Marshal(args)
		if err != nil {
			t.Fatal(err)
		}
		return []llm.Block{{Type: llm.BlockToolUse, ToolUseID: call, ToolName: name, ToolInput: raw}}
	}
	text := func(value string) []llm.Block { return []llm.Block{{Type: llm.BlockText, Text: value}} }
	nextOpen := func(question string) *proto.InputRequest {
		t.Helper()
		for {
			u := nextInputAcceptanceUpdate(t, ctx, first)
			if u.InputRequests == nil {
				continue
			}
			requests := u.InputRequests
			if requests.Snapshot || requests.ClosedId != "" || len(requests.Opened) != 1 {
				t.Fatalf("expected exactly one open for %q, got %v", question, requests)
			}
			req := requests.Opened[0]
			if req.Question != question || req.Kind != "prose" || req.Id == "" {
				t.Fatalf("bad request for %q: %v", question, req)
			}
			expectInputAcceptanceState(t, ctx, second, state(false, "", req))
			return req
		}
	}
	childModel.responses <- tool(agenttools.AskUser, "child-ask", map[string]string{"question": release})
	task, err := manager.Launch(ctx, dispatch.Spec{Mode: dispatch.Agentic, ConversationID: main, WorkDir: t.TempDir(), Task: "Run release tests", Tools: []string{agenttools.AskUser}})
	if err != nil {
		t.Fatal(err)
	}
	releaseReq := nextOpen(release)
	if !strings.Contains(releaseReq.Source, task.ID) || !strings.Contains(releaseReq.Source, task.Task) {
		t.Fatalf("missing originating task attribution: %v", releaseReq)
	}

	select {
	case result := <-childModel.questionRecorded:
		if !strings.Contains(result, "Question recorded as "+releaseReq.Id) {
			t.Fatalf("unexpected child tool result: %q", result)
		}
	case <-ctx.Done():
		t.Fatalf("child did not advance past the tool before any human answer: %v", ctx.Err())
	}

	child := attachForInputAcceptance(t, ctx, b, task.ChildID)
	expectInputAcceptanceState(t, ctx, child, &proto.InputRequestState{ConversationId: task.ChildID, Snapshot: true})
	mainModel.responses <- tool(agenttools.AskUser, "main-ask", map[string]string{"question": window})
	mainModel.responses <- text("I'll prepare the deployment notes meanwhile.")
	completeInputAcceptanceTurn(t, ctx, a, main, "Prepare deployment notes")
	windowReq := nextOpen(window)
	if windowReq.Id == releaseReq.Id || windowReq.Source != "" {
		t.Fatalf("bad main request: %v", windowReq)
	}

	childModel.responses <- text("The independent release checks finished successfully.")
	completed, err := manager.Wait(ctx, main, task.ID)
	if err != nil || completed.Status != "completed" {
		t.Fatalf("child did not finish before its answer: %v, %v", completed, err)
	}

	resolve := func(id, quote string) []llm.Block {
		return tool(agenttools.ResolveUserInput, "resolve-"+id, map[string]string{"request_id": id, "reply_quote": quote})
	}
	// Deliberately try resolving using a quote not in the latest human message.
	mainModel.responses <- resolve(releaseReq.Id, "Use release 2.1")
	mainModel.responses <- text("Acknowledged the unrelated update.")
	completeInputAcceptanceTurn(t, ctx, a, main, "The build logs were uploaded.")
	select {
	case prompt := <-mainModel.laterTurnContext:
		for _, req := range []*proto.InputRequest{releaseReq, windowReq} {
			if !strings.Contains(prompt, req.Id) || !strings.Contains(prompt, req.Question) {
				t.Fatalf("later main turn is missing open request %s", req.Id)
			}
		}
	default:
		t.Fatal("did not capture the later main turn's model context")
	}
	open := []*proto.InputRequest{releaseReq, windowReq}
	if open[0].Id > open[1].Id {
		open[0], open[1] = open[1], open[0]
	}
	expectInputAcceptanceState(t, ctx, attachForInputAcceptance(t, ctx, a, main), state(true, "", open...))

	mainModel.responses <- resolve(releaseReq.Id, "Use release 2.1")
	mainModel.responses <- text("Release 2.1 it is.")
	completeInputAcceptanceTurn(t, ctx, a, main, "Use release 2.1")
	both(state(false, releaseReq.Id))
	disconnect()
	first = attachForInputAcceptance(t, ctx, taskObserverClient(t, s), main)
	expectInputAcceptanceState(t, ctx, first, state(true, "", windowReq))

	mainModel.responses <- tool(agenttools.WithdrawUserInput, "withdraw-window", map[string]string{"request_id": windowReq.Id})
	mainModel.responses <- text("No deployment window is needed now.")
	completeInputAcceptanceTurn(t, ctx, b, main, "The deployment was canceled.")
	both(state(false, windowReq.Id))
	expectInputAcceptanceState(t, ctx, attachForInputAcceptance(t, ctx, b, main), state(true, ""))
	expectInputAcceptanceState(t, ctx, attachForInputAcceptance(t, ctx, b, task.ChildID), &proto.InputRequestState{ConversationId: task.ChildID, Snapshot: true})
}
