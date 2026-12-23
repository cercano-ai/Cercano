package loopcompact

import (
	"context"
	"testing"

	"cercano/source/server/internal/compaction"
	"cercano/source/server/internal/compactor"
	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/llm"
	"cercano/source/server/pkg/config"
)

// truncatedSummaryText is NONEMPTY and parses: GOAL and STATE are complete
// sections and OPEN is cut mid-sentence — the exact shape a model emits when
// it runs out of output budget partway through a summary. Before the
// truncation fix, the loop summarizer parsed this half-finished summary and
// accepted it, silently discarding the rest of the working memory.
const truncatedSummaryText = "GOAL: ship the summary truncation fix\n" +
	"STATE: reproducer drafted, wiring rejection next\n" +
	"OPEN: reject truncated summar"

// truncatingProvider serves truncatedSummaryText with a configurable stop
// reason and records each wire request so tests can assert the token
// allowance on the ChatRequest.
type truncatingProvider struct {
	name     string
	stop     string
	requests []llm.ChatRequest
}

func (p *truncatingProvider) Name() string                       { return p.name }
func (*truncatingProvider) Capabilities() inference.Capabilities { return inference.Capabilities{} }
func (p *truncatingProvider) Chat(_ context.Context, r llm.ChatRequest) (llm.ChatResponse, error) {
	p.requests = append(p.requests, r)
	return llm.ChatResponse{
		Blocks:     []llm.Block{{Type: llm.BlockText, Text: truncatedSummaryText}},
		StopReason: p.stop,
		Usage:      llm.TokenUsage{Input: llm.ReportedTokens(21), Output: llm.ReportedTokens(9)},
	}, nil
}
func (*truncatingProvider) StreamChat(context.Context, llm.ChatRequest) (llm.StreamReader, error) {
	panic("unexpected stream")
}

func cloudTruncatingTiers(p inference.Provider) inference.Tiers {
	return inference.Tiers{Destinations: map[config.Destination]inference.Candidate{
		config.DestinationSecondary: {Provider: p, IsCloud: true},
	}}
}

func TestSummarizerRejectsTruncatedSummary(t *testing.T) {
	for _, tc := range []struct {
		name   string
		stop   string
		reject bool
	}{
		{name: "length cut-off", stop: llm.StopReasonLength, reject: true},
		{name: "max_tokens cut-off", stop: llm.StopReasonMaxTokens, reject: true},
		{name: "natural stop accepted", stop: "end_turn", reject: false},
		{name: "empty stop accepted", stop: "", reject: false},
	} {
		t.Run(tc.name, func(t *testing.T) {
			p := &truncatingProvider{name: "secondary", stop: tc.stop}
			summarize := BuildSummarizer(WiringDeps{Candidates: func() inference.Tiers { return cloudTruncatingTiers(p) }})
			ctx, meter := compaction.WithUsageMeter(t.Context())
			summary, err := summarize(ctx, []llm.Message{{Role: llm.RoleUser, Blocks: []llm.Block{{Type: llm.BlockText, Text: "long working history"}}}})
			if (err != nil) != tc.reject {
				t.Fatalf("stop=%q err=%v, want rejection=%t", tc.stop, err, tc.reject)
			}
			if tc.reject {
				if !summary.IsEmpty() {
					t.Fatalf("rejected summary must return the zero StructuredSummary, got %+v", summary)
				}
			} else if summary.Goal == "" {
				t.Fatalf("naturally stopped summary must parse, got %+v", summary)
			}
			// The provider billed the call either way: usage must be recorded
			// through the rejection path, not lost.
			got := meter.Snapshot()
			if got.Calls != 1 || got.Reported() != 30 {
				t.Fatalf("usage lost across rejection: %+v", got)
			}
		})
	}
}

func TestCompactLoopHistoryPreservedWhenSummaryTruncated(t *testing.T) {
	p := &truncatingProvider{name: "secondary", stop: llm.StopReasonLength}
	summarize := BuildSummarizer(WiringDeps{Candidates: func() inference.Tiers { return cloudTruncatingTiers(p) }})
	var events []PassEvent
	c := New(Options{Config: compactor.Config{ActivationFloorTokens: 1, SegmentTokens: 100, VerbatimRecent: 2}, Summarize: summarize, OnPass: func(ev PassEvent) { events = append(events, ev) }})
	hist := bigHistory(8, 60)
	got, _, err := c.CompactLoopHistory(t.Context(), hist)
	if err == nil {
		t.Fatal("a length-truncated summary must fail the pass, not compact onto a half-finished summary")
	}
	if len(got) != len(hist) {
		t.Fatalf("failed pass replaced history: %d messages, want the original %d", len(got), len(hist))
	}
	if len(events) != 1 || events[0].Outcome != OutcomeFailed || events[0].Reason != "summary_truncated" {
		t.Fatalf("pass telemetry must name the truncation, got %+v", events)
	}
	for i := range hist {
		if got[i].Blocks[0].Text != hist[i].Blocks[0].Text {
			t.Fatalf("message %d replaced by the failed pass", i)
		}
	}
}

func TestCloudSummaryAllowanceIsFourTimesOutputReserve(t *testing.T) {
	p := &truncatingProvider{name: "secondary", stop: "end_turn"}
	summarize := BuildSummarizer(WiringDeps{Candidates: func() inference.Tiers { return cloudTruncatingTiers(p) }})
	if _, err := summarize(t.Context(), []llm.Message{{Role: llm.RoleUser, Blocks: []llm.Block{{Type: llm.BlockText, Text: "work"}}}}); err != nil {
		t.Fatal(err)
	}
	if len(p.requests) != 1 {
		t.Fatalf("summarizer calls=%d, want 1", len(p.requests))
	}
	// The old cloud allowance equaled the 1024-token output reserve, leaving no
	// headroom: a model that actually used its target budget hit the cap and
	// emitted exactly the half-finished summary this fix rejects. The cloud
	// loop summary allowance must be four times that reserve.
	if got, want := p.requests[0].MaxTokens, 4096; got != want {
		t.Fatalf("cloud summary MaxTokens=%d, want %d", got, want)
	}
}

func TestLocalSummaryReserveStaysCapacityAware(t *testing.T) {
	// The local path keeps its capacity-aware bounds: chunk packing against
	// the serving window with the standard output reserve. It must NOT
	// inherit the flat cloud allowance, which would overflow a small local
	// context window.
	cfg := config.Config{}
	cfg.MistralRS.MaxSeqLen = 4096
	cfg.TaskAssignments = map[config.Task]config.TaskAssignment{
		config.TaskCompaction: {Destination: config.DestinationLocal, Quality: config.CostStandard},
	}
	p := &truncatingProvider{name: "local", stop: "end_turn"}
	tiers := inference.Tiers{
		TaskFor:  cfg.TaskAssignment,
		Open:     p,
		ModelFor: func(inference.Selection, config.Tier) string { return "local-model" },
	}
	summarize := BuildSummarizer(WiringDeps{Cfg: cfg, Candidates: func() inference.Tiers { return tiers }})
	summary, err := summarize(t.Context(), bigHistory(8, 60))
	if err != nil {
		t.Fatal(err)
	}
	if summary.Goal == "" {
		t.Fatal("local summary must parse")
	}
	if len(p.requests) < 2 {
		t.Fatalf("capacity-aware chunking lost: calls=%d, want >=2 for a history vs a 4096 window", len(p.requests))
	}
	for i, r := range p.requests {
		if r.MaxTokens != compaction.DefaultSummaryOutputReserve {
			t.Fatalf("local request %d MaxTokens=%d, want the capacity-aware reserve %d", i, r.MaxTokens, compaction.DefaultSummaryOutputReserve)
		}
	}
}
