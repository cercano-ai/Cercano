package persistence

import (
	"context"
	"errors"
	"fmt"
	"testing"

	"cercano/source/server/internal/conversation"
)

func TestLegacyWriteResult(t *testing.T) {
	canceled := context.Canceled
	for _, c := range []struct {
		boundary LegacyWriteBoundary
		refusal  error
	}{
		{LegacyTurnAppend, &conversation.TurnWriteRefused{Err: canceled}},
		{LegacyNotificationAck, &conversation.NotificationWriteRefused{Err: canceled}},
		{LegacyCompactionSave, &conversation.CompactionWriteRefused{Err: canceled}},
	} {
		check := func(boundary LegacyWriteBoundary, err error, want conversation.MutationEvidence) {
			t.Helper()
			if got := LegacyWriteResult(boundary, err); got.Err != err || got.Evidence() != want {
				t.Fatalf("boundary %v, err %T: got %+v, want evidence %v and original error", boundary, err, got, want)
			}
		}
		check(c.boundary, c.refusal, conversation.OutcomeNotEntered)
		check(0, c.refusal, conversation.OutcomeUnknown)
		for _, err := range []error{nil, canceled, fmt.Errorf("outer: %w", c.refusal), errors.Join(c.refusal, errors.New("independent failure")), (*conversation.TurnWriteRefused)(nil)} {
			check(c.boundary, err, conversation.OutcomeUnknown)
		}
	}
}

func TestLegacyTaskFinishResult(t *testing.T) {
	for _, c := range []struct {
		applied, duplicate bool
		err                error
		want               conversation.MutationEvidence
	}{
		{false, false, nil, conversation.OutcomeUnknown},
		{true, false, nil, conversation.OutcomeCommitted},
		{false, true, nil, conversation.OutcomeNoOp},
		{true, true, nil, conversation.OutcomeUnknown},
		{true, false, context.Canceled, conversation.OutcomeUnknown},
		{false, true, context.Canceled, conversation.OutcomeUnknown},
	} {
		got := TaskFinishResult(conversation.TaskFinishOutcome{Applied: c.applied, AlreadyTerminal: c.duplicate}, c.err)
		if got.Err != c.err || got.Evidence() != c.want {
			t.Fatalf("typed %+v: got %+v", c, got)
		}
		if !c.duplicate {
			got = LegacyTaskFinishResult(c.applied, c.err)
			if got.Err != c.err || got.Evidence() != c.want {
				t.Fatalf("legacy %+v: got %+v", c, got)
			}
		}
	}
}
