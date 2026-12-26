package resilience

import (
	"context"
	"testing"
	"time"

	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/llm"
	"cercano/source/server/pkg/config"
)

// capBackupProvider is a fakeProvider that records each request's MaxTokens
// and, when maxOutput is set, reports it as the route's supported output cap.
// It stands in for a backup leg whose own model enforces a smaller output
// limit than the primary's: a request budgeted against the primary's cap must
// not reach it unclamped on a live mid-request failover.
type capBackupProvider struct {
	fakeProvider
	maxOutput int // 0 = the backup's cap is unknown
	maxTokens []int
}

func (p *capBackupProvider) TargetFor(model, tier string) llm.ServingRoute {
	route := llm.ServingRoute{Provider: p.name, Model: model}
	if p.maxOutput > 0 {
		route.MaxOutputTokens = p.maxOutput
		route.MaxOutputTokensKnown = true
	}
	return route
}

func (p *capBackupProvider) Chat(ctx context.Context, req inference.Call) (inference.Result, error) {
	p.maxTokens = append(p.maxTokens, req.MaxTokens)
	return p.fakeProvider.Chat(ctx, req)
}

func TestLiveFailoverBoundsMaxTokensToBackupCap(t *testing.T) {
	cases := []struct {
		name          string
		backupCap     int // 0 = unknown
		reqMaxTokens  int
		wantMaxTokens int
	}{
		{"known backup cap bounds a larger request", 16384, 32000, 16384},
		{"unknown backup cap falls back to the default budget", 0, 32000, config.DefaultToolLoopMaxTokensPerTurn},
		{"request within the default passes unchanged when cap unknown", 0, 4096, 4096},
		{"request below a known cap is never raised", 32000, 8192, 8192},
		{"zero means provider default and stays zero", 0, 0, 0},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			primary := &fakeProvider{name: "primary", outcome: []error{busyErr("primary", 0), busyErr("primary", 0)}}
			backup := &capBackupProvider{
				fakeProvider: fakeProvider{name: "backup"},
				maxOutput:    tc.backupCap,
			}
			p := New(primary, Options{Backup: backup})
			p.sleep = func(context.Context, time.Duration) bool { return true }
			if _, err := p.Chat(t.Context(), inference.Call{
				Model: "primary-model", MaxTokens: tc.reqMaxTokens,
			}); err != nil {
				t.Fatalf("Chat: %v", err)
			}
			if len(backup.maxTokens) == 0 {
				t.Fatal("backup was never called")
			}
			if got := backup.maxTokens[0]; got != tc.wantMaxTokens {
				t.Errorf("backup request MaxTokens = %d, want %d", got, tc.wantMaxTokens)
			}
		})
	}
}
