package agent

import (
	"bytes"
	"crypto/sha256"
	"encoding/gob"
	"encoding/json"
	"fmt"
	"io"

	"cercano/source/server/internal/llm"
)

// The wire DTOs intentionally contain values only, never ToolLoopInput, live
// providers, registries, permission stores, callbacks, or execution contexts.
const checkpointMagic = "CERCANO-LOOP-1\n"

func init() {
	gob.Register(map[string]any{})
	gob.Register([]any{})
	gob.Register(json.RawMessage{})
	gob.Register(json.Number(""))
}

type checkpointWire struct {
	Reason             string
	History            []llm.Message
	ProtectedPrefix    int
	PriorHistoryCount  int
	Iterations         int
	Pending            *pendingWire
	Tokens             TokenBudget
	Progress           progressWire
	Errors             int
	TruncationErrors   int
	CumulativeIn       int
	CumulativeOut      int
	LastIn             int
	LastOut            int
	LastBudget         RequestBudgetResult
	CalledTools        []string
	ToolCallCount      int
	SeenToolUse        map[string]bool
	HydratedTools      map[string]bool
	Profile            Profile
	Route              *llm.ServingRoute
	ContextWindow      int
	ContextWindowKnown bool
}

type pendingWire struct {
	Response           llm.ChatResponse
	Calls              []llm.Block
	FinalText          string
	Flatten            bool
	Results            []llm.Block
	TruncRejections    int
	WatchdogIntervened bool
}

type progressWire struct {
	Completed         int
	Failed            int
	RecentActions     []string
	RecentInspections []string
	Detect            bool
	Observations      map[[32]byte][32]byte
	Repeated          int
	Warned            bool
}

func encodeLoopCheckpoint(v *LoopCheckpoint) *checkpointWire {
	if v == nil {
		return nil
	}
	return &checkpointWire{
		Reason:             v.Reason,
		History:            v.history,
		ProtectedPrefix:    v.protectedPrefix,
		PriorHistoryCount:  v.priorHistoryCount,
		Iterations:         v.iterations,
		Pending:            encodeloopPending(v.pending),
		Tokens:             v.tokens,
		Progress:           *encodeexecutionProgress(&v.progress),
		Errors:             v.errors,
		TruncationErrors:   v.truncationErrors,
		CumulativeIn:       v.cumulativeIn,
		CumulativeOut:      v.cumulativeOut,
		LastIn:             v.lastIn,
		LastOut:            v.lastOut,
		LastBudget:         v.lastBudget,
		CalledTools:        v.calledTools,
		ToolCallCount:      v.toolCallCount,
		SeenToolUse:        v.seenToolUse,
		HydratedTools:      v.hydratedTools,
		Profile:            v.profile,
		Route:              v.route,
		ContextWindow:      v.contextWindow,
		ContextWindowKnown: v.contextWindowKnown,
	}
}

func decodeLoopCheckpoint(v *checkpointWire) *LoopCheckpoint {
	if v == nil {
		return nil
	}
	return &LoopCheckpoint{
		Reason:             v.Reason,
		history:            v.History,
		protectedPrefix:    v.ProtectedPrefix,
		priorHistoryCount:  v.PriorHistoryCount,
		iterations:         v.Iterations,
		pending:            decodeloopPending(v.Pending),
		tokens:             v.Tokens,
		progress:           *decodeexecutionProgress(&v.Progress),
		errors:             v.Errors,
		truncationErrors:   v.TruncationErrors,
		cumulativeIn:       v.CumulativeIn,
		cumulativeOut:      v.CumulativeOut,
		lastIn:             v.LastIn,
		lastOut:            v.LastOut,
		lastBudget:         v.LastBudget,
		calledTools:        v.CalledTools,
		toolCallCount:      v.ToolCallCount,
		seenToolUse:        v.SeenToolUse,
		hydratedTools:      v.HydratedTools,
		profile:            v.Profile,
		route:              v.Route,
		contextWindow:      v.ContextWindow,
		contextWindowKnown: v.ContextWindowKnown,
	}
}

func encodeloopPending(v *loopPending) *pendingWire {
	if v == nil {
		return nil
	}
	return &pendingWire{
		Response:           v.response,
		Calls:              v.calls,
		FinalText:          v.finalText,
		Flatten:            v.flatten,
		Results:            v.results,
		TruncRejections:    v.truncRejections,
		WatchdogIntervened: v.watchdogIntervened,
	}
}

func decodeloopPending(v *pendingWire) *loopPending {
	if v == nil {
		return nil
	}
	return &loopPending{
		response:           v.Response,
		calls:              v.Calls,
		finalText:          v.FinalText,
		flatten:            v.Flatten,
		results:            v.Results,
		truncRejections:    v.TruncRejections,
		watchdogIntervened: v.WatchdogIntervened,
	}
}

func encodeexecutionProgress(v *executionProgress) *progressWire {
	if v == nil {
		return nil
	}
	return &progressWire{
		Completed:         v.completed,
		Failed:            v.failed,
		RecentActions:     v.recentActions,
		RecentInspections: v.recentInspections,
		Detect:            v.detect,
		Observations:      v.observations,
		Repeated:          v.repeated,
		Warned:            v.warned,
	}
}

func decodeexecutionProgress(v *progressWire) *executionProgress {
	if v == nil {
		return nil
	}
	return &executionProgress{
		completed:         v.Completed,
		failed:            v.Failed,
		recentActions:     v.RecentActions,
		recentInspections: v.RecentInspections,
		detect:            v.Detect,
		observations:      v.Observations,
		repeated:          v.Repeated,
		warned:            v.Warned,
	}
}

// EncodeLoopCheckpoint encodes a committed safe point losslessly. The caller
// must atomically store these bytes with its cumulative ledger and task state.
func EncodeLoopCheckpoint(c *LoopCheckpoint) ([]byte, error) {
	if err := validateCheckpoint(c); err != nil {
		return nil, err
	}
	var b bytes.Buffer
	if err := gob.NewEncoder(&b).Encode(encodeLoopCheckpoint(c)); err != nil {
		return nil, err
	}
	sum := sha256.Sum256(b.Bytes())
	out := append([]byte(checkpointMagic), sum[:]...)
	return append(out, b.Bytes()...), nil
}

// DecodeLoopCheckpoint rejects unknown formats and corrupt state. Decoding is
// not authorization to resume: durable task ownership must first be claimed.
func DecodeLoopCheckpoint(data []byte) (*LoopCheckpoint, error) {
	if !bytes.HasPrefix(data, []byte(checkpointMagic)) {
		return nil, fmt.Errorf("unknown loop checkpoint version")
	}
	body := data[len(checkpointMagic):]
	if len(body) < sha256.Size {
		return nil, fmt.Errorf("truncated checkpoint")
	}
	sum := sha256.Sum256(body[sha256.Size:])
	if !bytes.Equal(sum[:], body[:sha256.Size]) {
		return nil, fmt.Errorf("corrupt checkpoint checksum")
	}
	d := gob.NewDecoder(bytes.NewReader(body[sha256.Size:]))
	var w checkpointWire
	if err := d.Decode(&w); err != nil {
		return nil, fmt.Errorf("corrupt loop checkpoint: %w", err)
	}
	var extra any
	if err := d.Decode(&extra); err != io.EOF {
		return nil, fmt.Errorf("trailing checkpoint data")
	}
	c := decodeLoopCheckpoint(&w)
	if err := validateCheckpoint(c); err != nil {
		return nil, err
	}
	return c, nil
}
func validateCheckpoint(c *LoopCheckpoint) error {
	if c == nil || (c.Reason != "iterations" && c.Reason != "tokens" && c.Reason != "requested") {
		return fmt.Errorf("invalid checkpoint reason")
	}
	if c.iterations < 0 || c.protectedPrefix < 0 || c.protectedPrefix > len(c.history) || c.priorHistoryCount < 0 || c.cumulativeIn < 0 || c.cumulativeOut < 0 || c.toolCallCount < 0 || c.contextWindow < 0 {
		return fmt.Errorf("invalid checkpoint accounting")
	}
	return nil
}
