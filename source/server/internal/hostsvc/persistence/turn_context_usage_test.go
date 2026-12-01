package persistence

import (
	"context"
	"errors"
	"testing"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
)

type legacyUsageStore struct {
	conversation.Store
	save func() error
}

func (s legacyUsageStore) SaveContextUsage(context.Context, conversation.ContextUsage) error {
	return s.save()
}

type evidenceUsageStore struct {
	legacyUsageStore
	saveResult func() conversation.StorageResult
}

func (s evidenceUsageStore) SaveContextUsageResult(context.Context, conversation.ContextUsage) conversation.StorageResult {
	return s.saveResult()
}

func TestSaveTurnContextUsageEvidence(t *testing.T) {
	writeErr := errors.New("test write error")
	for _, tc := range []struct {
		name               string
		scoped, legacyOnly bool
		evidence           conversation.MutationEvidence
		err                error
		want               conversation.WriteDisposition
	}{
		{name: "unscoped uses legacy entry point", err: writeErr},
		{name: "scoped legacy nil is not proof", scoped: true, legacyOnly: true, want: conversation.WriteUncertain},
		{name: "scoped legacy error is not proof", scoped: true, legacyOnly: true, err: writeErr, want: conversation.WriteUncertain},
		{name: "proven refusal may be dropped", scoped: true, evidence: conversation.OutcomeNotEntered, err: writeErr, want: conversation.WriteAbandoned},
		{name: "proven rollback may be dropped", scoped: true, evidence: conversation.OutcomeRolledBack, err: writeErr, want: conversation.WriteAbandoned},
	} {
		t.Run(tc.name, func(t *testing.T) {
			var begun, attempts, recorded int
			var diagnostic broker.FailureDiagnostic
			ctx := broker.WithFailureRecorder(context.Background(), func(d broker.FailureDiagnostic) { diagnostic = d })
			if tc.scoped {
				ctx = conversation.WithForegroundAccounting(ctx, &conversation.ForegroundAccounting{
					BeginWrite: func(p conversation.WritePolicy) (func(conversation.StorageResult) error, error) {
						begun++
						return func(r conversation.StorageResult) error {
							recorded++
							if p.Disposition(r) != tc.want || !errors.Is(r.Err, tc.err) {
								t.Errorf("policy=%v result=%+v, want disposition %v and error %v", p, r, tc.want, tc.err)
							}
							return nil
						}, nil
					},
				})
			}
			attempt := func(legacy bool) {
				attempts++
				if legacy != (!tc.scoped || tc.legacyOnly) || (begun == 1) != tc.scoped || recorded != 0 {
					t.Errorf("wrong entry point or ordering: legacy=%t begun=%d recorded=%d", legacy, begun, recorded)
				}
			}
			legacy := legacyUsageStore{save: func() error { attempt(true); return tc.err }}
			var store conversation.Store = legacy
			if !tc.legacyOnly {
				store = evidenceUsageStore{legacyUsageStore: legacy, saveResult: func() conversation.StorageResult {
					attempt(false)
					return conversation.NewStorageResult(tc.evidence, tc.err)
				}}
			}
			if err := saveTurnContextUsage(ctx, store, conversation.ContextUsage{}); !errors.Is(err, tc.err) {
				t.Errorf("error=%v, want %v", err, tc.err)
			}
			if attempts != 1 || begun != recorded || (recorded == 1) != tc.scoped || (diagnostic.Category == broker.CauseUsageWrite) != (tc.want == conversation.WriteUncertain) {
				t.Fatalf("attempts=%d begun=%d recorded=%d diagnostic=%+v", attempts, begun, recorded, diagnostic)
			}
		})
	}
}
