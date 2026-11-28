package agent

import (
	"encoding/json"
	"maps"
	"slices"

	"cercano/source/server/internal/llm"
)

// LoopCheckpoint is an opaque, in-memory safe-boundary continuation. Hosts must
// retain the original trusted configuration and reattach live permission gates.
// It is deliberately independent of taskrun. It is NOT a crash/in-flight journal
// or a persistence format: recovery may only use a separately committed pause.
// Resume a checkpoint once, with one owner; concurrent/repeated resumes are not
// supported. No allowance or permission can be supplied by model tool arguments.
type LoopCheckpoint struct {
	Reason                                         string // "iterations", "tokens", or "requested"
	history                                        []llm.Message
	protectedPrefix, priorHistoryCount, iterations int
	pending                                        *loopPending
	tokens                                         TokenBudget
	progress                                       executionProgress
	errors, truncationErrors                       int
	cumulativeIn, cumulativeOut                    int
	lastIn, lastOut                                int
	lastBudget                                     RequestBudgetResult
	calledTools                                    []string
	toolCallCount                                  int
	seenToolUse, hydratedTools                     map[string]bool
	profile                                        Profile
	route                                          *llm.ServingRoute
	contextWindow                                  int
	contextWindowKnown                             bool
}

type loopPending struct {
	response  llm.ChatResponse
	calls     []llm.Block
	finalText string
	flatten   bool
	// Results are drained completed outcomes not yet appended as a whole batch.
	// They must be retained even when history contains unmatched tool uses.
	results            []llm.Block
	truncRejections    int
	watchdogIntervened bool
}

// Clone transcript values directly: JSON round trips discard ProviderExtras and
// normalize raw arguments, both of which must survive a continuation exactly.
func copyExtra(value any) any {
	switch v := value.(type) {
	case map[string]any:
		out := maps.Clone(v)
		for k, item := range out {
			out[k] = copyExtra(item)
		}
		return out
	case []any:
		out := slices.Clone(v)
		for i, item := range out {
			out[i] = copyExtra(item)
		}
		return out
	case json.RawMessage:
		return slices.Clone(v)
	case []byte:
		return slices.Clone(v)
	default:
		return value
	}
}

func copyBlocks(blocks []llm.Block) []llm.Block {
	out := slices.Clone(blocks)
	for i := range out {
		out[i].ToolInput = slices.Clone(out[i].ToolInput)
		if out[i].ProviderExtras != nil {
			out[i].ProviderExtras = copyExtra(out[i].ProviderExtras).(map[string]any)
		}
	}
	return out
}

func copyHistory(history []llm.Message) []llm.Message {
	out := slices.Clone(history)
	for i := range out {
		out[i].Blocks = copyBlocks(out[i].Blocks)
	}
	return out
}

func (c *LoopCheckpoint) clone() *LoopCheckpoint {
	out := *c
	out.history = copyHistory(c.history)
	if c.pending != nil {
		batch := *c.pending
		batch.response.Blocks = copyBlocks(c.pending.response.Blocks)
		if c.pending.response.Route != nil {
			route := *c.pending.response.Route
			batch.response.Route = &route
		}
		batch.calls = copyBlocks(c.pending.calls)
		batch.results = copyBlocks(c.pending.results)
		out.pending = &batch
	}
	out.profile.AllowedTiers = maps.Clone(c.profile.AllowedTiers)
	out.profile.ExtraCaps = maps.Clone(c.profile.ExtraCaps)
	out.calledTools = slices.Clone(c.calledTools)
	out.seenToolUse = maps.Clone(c.seenToolUse)
	out.hydratedTools = maps.Clone(c.hydratedTools)
	out.progress.recentActions = slices.Clone(c.progress.recentActions)
	out.progress.recentInspections = slices.Clone(c.progress.recentInspections)
	out.progress.observations = maps.Clone(c.progress.observations)
	if c.route != nil {
		route := *c.route
		out.route = &route
	}
	return &out
}
