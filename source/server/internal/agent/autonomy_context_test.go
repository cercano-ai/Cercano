package agent

import (
	"context"
	"database/sql"
	"strings"
	"testing"

	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/llm"
)

type briefReaderFunc func(context.Context, string) (conversation.AutonomyRun, error)

func (f briefReaderFunc) GetActiveAutonomyRun(ctx context.Context, id string) (conversation.AutonomyRun, error) {
	return f(ctx, id)
}

func TestAutonomyContextRejectsUnapprovedOrInactiveContext(t *testing.T) {
	for _, tc := range []struct {
		name, state, conv, brief string
		err                      error
	}{
		{name: "missing", err: sql.ErrNoRows},
		{name: "wrong conversation", state: "running", conv: "other", brief: `{"goal":"secret-marker"}`},
		{name: "completed", state: "completed", conv: "mine", brief: `{"goal":"secret-marker"}`},
		{name: "abandoned", state: "abandoned", conv: "mine", brief: `{"goal":"secret-marker"}`},
		{name: "paused", state: "paused", conv: "mine", brief: `{"goal":"secret-marker"}`},
		{name: "malformed", state: "running", conv: "mine", brief: `broken`},
	} {
		t.Run(tc.name, func(t *testing.T) {
			ledger := briefReaderFunc(func(context.Context, string) (conversation.AutonomyRun, error) {
				return conversation.AutonomyRun{State: tc.state, ConversationID: tc.conv, BriefJSON: tc.brief}, tc.err
			})
			p := &mockProvider{caps: inference.Capabilities{SupportsTools: true}, scripts: [][]llm.Block{{{Type: llm.BlockText, Text: "done"}}}}
			_, err := RunToolLoop(t.Context(), ToolLoopInput{Provider: p, Registry: agenttools.NewRegistry(), Permissions: NewStaticPermissionStore(ModeBypass), ConversationID: "mine", Profile: AutonomousProfile(), Autonomy: ledger, System: "base", UserInput: "continue"})
			if err != nil {
				t.Fatal(err)
			}
			if p.reqs[0].System != "base" {
				t.Fatalf("injected unapproved context: %s", p.reqs[0].System)
			}
		})
	}
}

func TestAutonomyContextFreshAcrossCompactionAndFinalization(t *testing.T) {
	p := &mockProvider{caps: inference.Capabilities{SupportsTools: true}, scripts: [][]llm.Block{
		{{Type: llm.BlockToolUse, ToolUseID: "one", ToolName: "tool_a", ToolInput: []byte(`{}`)}},
		{{Type: llm.BlockToolUse, ToolUseID: "two", ToolName: "tool_a", ToolInput: []byte(`{}`)}},
		{{Type: llm.BlockText, Text: "done"}},
	}}
	reads, compactions := 0, 0
	ledger := briefReaderFunc(func(_ context.Context, id string) (conversation.AutonomyRun, error) {
		if id != "mine" {
			t.Fatalf("ledger conversation=%s", id)
		}
		reads++
		if reads == 3 {
			return conversation.AutonomyRun{}, sql.ErrNoRows
		}
		goal := "original-marker"
		if reads == 2 {
			goal = "revised-marker"
		}
		return conversation.AutonomyRun{ConversationID: id, State: "running", BriefJSON: `{"goal":"` + goal + `"}`}, nil
	})
	reg := agenttools.NewRegistry()
	ran := false
	reg.MustRegister(stubTool{name: "tool_a", perm: agenttools.PermR, ran: &ran})
	_, err := RunToolLoop(t.Context(), ToolLoopInput{Provider: p, Registry: reg, Permissions: NewStaticPermissionStore(ModeBypass), ConversationID: "mine", Autonomy: ledger, System: "base", UserInput: "work", MaxIterations: 2, LoopCompactor: LoopCompactorFunc(func(_ context.Context, h []llm.Message) ([]llm.Message, int, error) { compactions++; return h, 0, nil })})
	if err != nil {
		t.Fatal(err)
	}
	if len(p.reqs) != 3 || reads != 3 || compactions != 2 {
		t.Fatalf("requests=%d reads=%d compactions=%d", len(p.reqs), reads, compactions)
	}
	for i, marker := range []string{"original-marker", "revised-marker"} {
		if strings.Count(p.reqs[i].System, marker) != 1 {
			t.Fatalf("request %d missing fresh unique brief", i)
		}
	}
	if strings.Contains(p.reqs[1].System, "original-marker") || p.reqs[2].System != "base" {
		t.Fatal("stale context survived refresh/finalization")
	}
	for _, req := range p.reqs {
		for _, msg := range req.Messages {
			for _, block := range msg.Blocks {
				if strings.Contains(block.Text, "-marker") {
					t.Fatal("brief leaked into compactable transcript")
				}
			}
		}
	}
}
