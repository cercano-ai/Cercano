package capabilities

import (
	"strings"
	"testing"
)

func TestBudgetReviewInstructionsDecisionRecovery(t *testing.T) {
	for _, check := range []struct {
		name    string
		clauses []string
	}{
		{"exact host IDs", []string{"copy the exact host-provided task_id and request_id from the same pending entry", "Never guess either ID or fill in blanks"}},
		{"one refresh on missing ID or rejection", []string{"If either ID is missing or a decision is rejected", "use the dedicated pending budget request listing tool to refresh the pending list", "at most once per request"}},
		{"fresh review", []string{"review the current evidence afresh", "do not replay the earlier decision"}},
		{"stop if absent or rejected again", []string{"If the request is absent or still lacks either ID after refresh", "If a decision is rejected after the refresh, stop retrying that request"}},
	} {
		t.Run(check.name, func(t *testing.T) {
			for _, clause := range check.clauses {
				if !strings.Contains(BudgetReviewInstructions, clause) {
					t.Errorf("budget review instructions missing %q", clause)
				}
			}
		})
	}
}
