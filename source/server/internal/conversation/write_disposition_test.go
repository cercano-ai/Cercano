package conversation

import (
	"context"
	"testing"
)

func TestWritePolicyDisposition(t *testing.T) {
	for _, tt := range []struct {
		evidence MutationEvidence
		want     [3]WriteDisposition // required, pre-entry abandonment, unapplied abandonment
	}{
		{OutcomeUnknown, [3]WriteDisposition{WriteUncertain, WriteUncertain, WriteUncertain}},
		{OutcomeCommitted, [3]WriteDisposition{WriteFulfilled, WriteFulfilled, WriteFulfilled}},
		{OutcomeNoOp, [3]WriteDisposition{WriteFulfilled, WriteFulfilled, WriteFulfilled}},
		{OutcomeNotEntered, [3]WriteDisposition{WritePending, WriteAbandoned, WriteAbandoned}},
		{OutcomeRolledBack, [3]WriteDisposition{WritePending, WritePending, WriteAbandoned}},
	} {
		for p, want := range tt.want {
			// Identical errors must not change the evidence or the disposition.
			if got := WritePolicy(p).Disposition(NewStorageResult(tt.evidence, context.Canceled)); got != want {
				t.Errorf("evidence %v policy %v: got %v, want %v", tt.evidence, p, got, want)
			}
		}
	}
	if got := WritePolicy(255).Disposition(NewStorageResult(OutcomeNotEntered, nil)); got != WritePending {
		t.Fatalf("invalid policy permitted abandonment: %v", got)
	}
}
