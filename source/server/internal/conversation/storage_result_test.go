package conversation

import (
	"context"
	"testing"
)

func TestStorageResultPreservesEvidenceAndError(t *testing.T) {
	if (StorageResult{}).Evidence() != OutcomeUnknown {
		t.Fatal("zero result supplied positive evidence")
	}
	for _, e := range []MutationEvidence{OutcomeUnknown, OutcomeNotEntered, OutcomeCommitted, OutcomeNoOp, OutcomeRolledBack, 255} {
		for _, err := range []error{nil, context.Canceled} {
			r := NewStorageResult(e, err)
			want := e
			if e == 255 {
				want = OutcomeUnknown
			}
			if r.Evidence() != want || r.Err != err {
				t.Fatalf("result for (%d, %v) = (%d, %v)", e, err, r.Evidence(), r.Err)
			}
		}
	}
}
