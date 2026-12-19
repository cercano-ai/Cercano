package ui

import (
	"errors"
	"strings"
	"testing"

	"cercano/source/clients/cli/internal/theme"
	"cercano/source/server/pkg/agentclient"
)

func TestCtxUsage_StartupWindow(t *testing.T) {
	m := New(nil, false)
	m.cumIn = 34_200
	if meter := stripAnsiCSI(m.renderContextMeter()); !strings.Contains(meter, "ctx not computed yet") {
		t.Errorf("startup meter = %q, want ctx not computed yet", meter)
	}

	updated, _ := m.Update(ctxUsageMsg{
		Used:                   34_200,
		Max:                    1_050_000,
		EstimatedRequestTokens: 34_200,
		ContextWindowKnown:     true,
		UsageSource:            "snapshot",
	})
	if meter := stripAnsiCSI(updated.(Model).renderContextMeter()); !strings.Contains(meter, "34.2k/1,050k") {
		t.Errorf("meter after context usage update = %q, want 34.2k/1,050k", meter)
	}
}

// The reported bug: loading a large conversation showed a context of 0. A
// failed poll means "unknown right now", so the last known reading must
// survive instead of being cleared to zero.
func TestCtxUsage_PollErrorRetainsLastKnownValues(t *testing.T) {
	m := Model{styles: theme.NewStyles(theme.Cracker()), convID: "c1"}

	m2, _ := m.Update(ctxUsageMsg{
		Used:                   52_000,
		Max:                    128_000,
		Raw:                    9_400_000,
		MessageTokens:          44_000,
		SystemTokens:           1_200,
		ToolSchemaTokens:       8_000,
		OutputReserveTokens:    8_192,
		EstimatedRequestTokens: 61_392,
		UsageSource:            "snapshot",
	})
	mm := m2.(Model)
	if mm.ctxEstimatedRequest != 61_392 || mm.ctxRaw != 9_400_000 {
		t.Fatalf("precondition failed: est=%d raw=%d", mm.ctxEstimatedRequest, mm.ctxRaw)
	}

	m3, _ := mm.Update(ctxUsageMsg{Err: errors.New("context deadline exceeded")})
	got := m3.(Model)

	if got.ctxEstimatedRequest != 61_392 {
		t.Errorf("estimated request cleared on poll error: %d, want 61392 retained", got.ctxEstimatedRequest)
	}
	if got.ctxRaw != 9_400_000 {
		t.Errorf("raw cleared on poll error: %d, want 9400000 retained", got.ctxRaw)
	}
	if got.ctxMessageTokens != 44_000 || got.ctxSystemTokens != 1_200 ||
		got.ctxToolSchemaTokens != 8_000 || got.ctxOutputReserveTokens != 8_192 {
		t.Errorf("accounting detail cleared on poll error: %+v", got)
	}
	if !got.ctxUsageStale {
		t.Error("a failed poll should mark the retained reading stale")
	}
	if got.compacting {
		t.Error("compacting should be cleared when the poll fails")
	}
}

func TestCtxUsage_SuccessfulPollCarriesProvenance(t *testing.T) {
	m := Model{styles: theme.NewStyles(theme.Cracker()), convID: "c1"}
	m2, _ := m.Update(ctxUsageMsg{
		Used:                   1_000,
		Max:                    128_000,
		EstimatedRequestTokens: 1_000,
		UsageSource:            "raw_estimate",
		UsageStale:             true,
	})
	got := m2.(Model)
	if got.ctxUsageSource != "raw_estimate" {
		t.Errorf("ctxUsageSource = %q, want \"raw_estimate\"", got.ctxUsageSource)
	}
	if !got.ctxUsageStale {
		t.Error("expected stale flag to be carried from the agent response")
	}
}

// An unknown reading must never render as a 0 / window meter, which reads as
// "this conversation has no context".
func TestContextView_UnknownUsageDoesNotRenderZeroMeter(t *testing.T) {
	c := &contextView{
		width:  100,
		styles: theme.NewStyles(theme.Cracker()),
		snapshot: contextSnapshot{
			Usage: &agentclient.ContextUsage{
				ModelMax:    128_000,
				UsageSource: "none",
			},
		},
	}
	head := c.renderHeader()
	if !strings.Contains(head, "not computed yet") {
		t.Errorf("unknown usage should say so, got %q", head)
	}
	if strings.Contains(head, "0 / 128,000") {
		t.Errorf("unknown usage must not render a zero meter, got %q", head)
	}
}

func TestContextView_ApproximateUsageIsMarked(t *testing.T) {
	c := &contextView{
		width:  100,
		styles: theme.NewStyles(theme.Cracker()),
		snapshot: contextSnapshot{
			Usage: &agentclient.ContextUsage{
				TokensUsed:             52_000,
				EstimatedRequestTokens: 52_000,
				MessageTokens:          52_000,
				ModelMax:               128_000,
				ContextWindowKnown:     true,
				UsageSource:            "raw_estimate",
			},
		},
	}
	head := c.renderHeader()
	if !strings.Contains(head, "approximate") {
		t.Errorf("a raw estimate should be marked approximate, got %q", head)
	}
}

func TestContextUsage_HistoryIsSeparateFromRequestMeter(t *testing.T) {
	styles := theme.NewStyles(theme.Cracker())
	c := &contextView{styles: styles, snapshot: contextSnapshot{
		Usage:      &agentclient.ContextUsage{UsageSource: "snapshot", EstimatedRequestTokens: 887278, MessageTokens: 864125, ModelMax: 1050000, ContextWindowKnown: true},
		Compaction: &agentclient.CompactionState{SentTokens: 4936958, Compacting: true},
	}}
	head := stripAnsiCSI(c.renderHeader())
	if !strings.Contains(head, "887,278 / 1,050,000") || !strings.Contains(head, "History before request trimming: 4,936,958 tokens") || !strings.Contains(head, "background compaction running") {
		t.Fatalf("ambiguous accounting: %s", head)
	}
	c.snapshot.Usage = &agentclient.ContextUsage{UsageSource: "none"}
	head = stripAnsiCSI(c.renderHeader())
	if !strings.Contains(head, "not computed yet") || !strings.Contains(head, "History before request trimming") {
		t.Fatalf("history-only state: %s", head)
	}
	m := Model{styles: styles, ctxUsageSource: "none", cumIn: 4936958, modelMaxTokens: 1050000}
	meter := stripAnsiCSI(m.renderContextMeter())
	if !strings.Contains(meter, "not computed yet") || strings.Contains(meter, "4,937") {
		t.Fatalf("history in meter: %s", meter)
	}
}
