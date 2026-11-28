package tools

import (
	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/capabilities"
	"cercano/source/server/internal/capabilities/agentadapter"
	"cercano/source/server/internal/capabilities/builtins"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/dispatch"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/locus"
	"cercano/source/server/internal/managedsettings"
	"cercano/source/server/internal/managedsettings/settingstest"
	"cercano/source/server/internal/taskrun"
	"cercano/source/server/pkg/config"
	"context"
	"encoding/json"
	"errors"
	v1 "github.com/bryancostanich/Cercano/source/enterpriseapi/v1"
	"testing"
	"time"
)

// Exercise the real engine -> host loop -> durable task inspect path, not a
// fabricated dispatch result. The blocked request also checks parent/wait
// cancellation independence before explicit stop.
func TestDelegationTaskTerminationIntegration(t *testing.T) {
	for _, managed := range []bool{false, true} {
		for _, outcome := range []string{"completed", "iteration_exhaustion", "cumulative_token_exhaustion", "execution_failure", "cancellation", "pre_loop_failure", "final_summary_normalized_usage"} {
			t.Run(map[bool]string{false: "ordinary/", true: "managed/"}[managed]+outcome, func(t *testing.T) {
				store, err := conversation.Open(":memory:")
				if err != nil {
					t.Fatal(err)
				}
				defer store.Close()
				if err = store.EnsureConversation(t.Context(), "parent", "", "model"); err != nil {
					t.Fatal(err)
				}
				p := &terminationProbe{historyProbeProvider: historyProbeProvider{name: "cloud", answer: "config.go:42 loads configuration; inspect the recorded tool evidence."}, outcome: outcome, started: make(chan struct{})}
				svc := New(nil, nil, func() conversation.Store { return store }, nil)
				reg := historyProbeRegistry()
				reg.MustRegister(agentadapter.AsTool(builtins.GetSharedSkill(), "", capabilities.Services{}))
				svc.SetRegistry(reg)
				installTestFailureLog(t, svc)
				if outcome == "cumulative_token_exhaustion" {
					svc.SetLoopCompactorFactory(func() agent.LoopCompactor {
						return agent.LoopCompactorFunc(func(_ context.Context, h []llm.Message) ([]llm.Message, int, error) { return h, 5, nil })
					})
				}
				tiers := inference.Tiers{Cloud: p, Open: p, ManagedRoute: func(context.Context, v1.Route, config.Destination) (inference.Candidate, error) {
					return inference.Candidate{Provider: p, IsCloud: true}, nil
				}}
				eng := dispatch.NewEngine(func() inference.Tiers { return tiers }, func() locus.Mode { return locus.CloudPrimary }, nil)
				eng.SetModelFor(func(bool, config.Tier) string { return "model" })
				eng.SetTaskAssignment(func(config.Task) config.TaskAssignment {
					return config.TaskAssignment{Quality: config.CostEconomy, Destination: config.DestinationPrimary}
				})
				cap := config.DelegationBudget{MaxIterations: 4, TokenBudget: 1000}
				if outcome == "iteration_exhaustion" {
					cap.MaxIterations = 1
				}
				if outcome == "cumulative_token_exhaustion" {
					cap.TokenBudget = 5
				}
				if outcome == "final_summary_normalized_usage" {
					cap = config.DelegationBudget{MaxIterations: 1, TokenBudget: 100}
				}
				if outcome == "pre_loop_failure" {
					cap = config.DelegationBudget{MaxIterations: -1, TokenBudget: -1}
				}
				eng.SetDelegationConfig(func() config.DelegationConfig { return config.DelegationConfig{Global: cap} })
				svc.SetEngine(eng)
				m, err := taskrun.New(store.(conversation.TaskStore), eng.Dispatch, nil)
				if err != nil {
					t.Fatal(err)
				}
				defer m.Close(context.Background())
				parent, cancel := context.WithCancel(t.Context())
				defer cancel()
				if managed {
					snapshot := settingstest.Snapshot("company", "1", "")
					snapshot.Policy.TaskDefaults[0].Task = string(config.TaskInvestigation)
					parent = managedsettings.WithSnapshot(parent, snapshot)
				}
				accepted, err := m.Launch(parent, dispatch.Spec{Mode: dispatch.Agentic, RoutingTask: config.TaskInvestigation, ConversationID: "parent", Task: "Read configuration", Tools: []string{"Read", "Grep"}})
				if err != nil {
					t.Fatal(err)
				}
				wait, stopWait := context.WithTimeout(t.Context(), 5*time.Second)
				defer stopWait()
				if outcome == "cancellation" {
					select {
					case <-p.started:
					case <-wait.Done():
						t.Fatal(wait.Err())
					}
					cancel()
					waiter, cancelWait := context.WithCancel(t.Context())
					cancelWait()
					if _, err = m.Wait(waiter, "parent", accepted.ID); !errors.Is(err, context.Canceled) {
						t.Fatalf("wait=%v", err)
					}
					record, err := m.Inspect(wait, "parent", accepted.ID)
					if err != nil || record.Status != "running" {
						t.Fatalf("parent/wait canceled child: %+v %v", record, err)
					}
					if _, err = m.Stop(wait, "parent", accepted.ID); err != nil {
						t.Fatal(err)
					}
				}
				if _, err = m.Wait(wait, "parent", accepted.ID); err != nil {
					t.Fatal(err)
				}
				record, err := m.Inspect(wait, "parent", accepted.ID)
				if err != nil {
					t.Fatal(err)
				}
				var result dispatch.Result
				if err = json.Unmarshal(record.ResultJSON, &result); err != nil {
					t.Fatal(err)
				}
				if outcome == "pre_loop_failure" {
					if result.Termination != "execution_failure" || record.Status != "failed" || len(p.requests) != 0 {
						t.Fatalf("pre-loop failure not persisted: %+v", record)
					}
					return
				}
				wantTermination := outcome
				if outcome == "final_summary_normalized_usage" {
					wantTermination = "cumulative_token_exhaustion"
					if result.Text != "retained summary" || record.Status != "completed" || len(p.requests) != 2 {
						t.Fatalf("final summary not persisted: result=%+v status=%s requests=%d", result, record.Status, len(p.requests))
					}
				}
				if result.Termination != wantTermination {
					t.Fatalf("termination=%s want %s; record=%+v", result.Termination, wantTermination, record)
				}
				if result.Text == "" || result.SubConversationID == "" || len(result.GrantedTools) < 2 {
					t.Fatalf("lost partial evidence or permissions: %+v", result)
				}
				wantTools := 2
				if managed {
					wantTools++
				}
				if len(result.GrantedTools) != wantTools {
					t.Fatalf("unexpected grants: %v", result.GrantedTools)
				}
				for _, tool := range result.GrantedTools {
					if tool != "Read" && tool != "Grep" && !(managed && tool == "get_shared_skill") {
						t.Fatalf("unexpected grant %s", tool)
					}
				}
				if outcome == "cancellation" && record.Status != "stopped" {
					t.Fatalf("status=%s", record.Status)
				}
			})
		}
	}
}

type terminationProbe struct {
	historyProbeProvider
	outcome string
	started chan struct{}
}

func (p *terminationProbe) StreamChat(ctx context.Context, r llm.ChatRequest) (llm.StreamReader, error) {
	if p.outcome == "final_summary_normalized_usage" {
		p.requests = append(p.requests, r)
		events := []llm.StreamEvent{{Type: llm.EventMessageStart}}
		usage := llm.TokenUsage{Input: llm.ReportedTokens(10)}
		if len(r.Tools) == 0 {
			events = append(events, llm.StreamEvent{Type: llm.EventTextDelta, TextDelta: "retained summary"})
			usage.Input = llm.ReportedTokens(100)
		} else {
			events = append(events, llm.StreamEvent{Type: llm.EventToolUseStart, ToolName: "Read", ToolUseID: "summary-read"}, llm.StreamEvent{Type: llm.EventToolUseInputDelta, TextDelta: "{}"}, llm.StreamEvent{Type: llm.EventToolUseStop})
		}
		events = append(events, llm.StreamEvent{Type: llm.EventMessageStop, StopReason: "end_turn", Usage: usage})
		return &sliceStream{events: events}, nil
	}
	if len(p.requests) == 1 {
		if p.outcome == "execution_failure" {
			return nil, errors.New("synthetic provider failure")
		}
		if p.outcome == "cancellation" {
			close(p.started)
			<-ctx.Done()
			return nil, ctx.Err()
		}
	}
	if len(r.Tools) == 0 {
		// An empty final cap-summary must still retain the completed tool evidence.
		return &sliceStream{events: []llm.StreamEvent{{Type: llm.EventMessageStart}, {Type: llm.EventMessageStop, StopReason: "end_turn"}}}, nil
	}
	return p.historyProbeProvider.StreamChat(ctx, r)
}
