package persistence

import "cercano/source/server/internal/conversation"

// LegacyWriteBoundary identifies a single legacy storage invocation, not an
// aggregate producer error or the error latch for a void callback.
type LegacyWriteBoundary uint8

const (
	LegacyTurnAppend LegacyWriteBoundary = iota + 1
	LegacyNotificationAck
	LegacyCompactionSave
)

// LegacyWriteResult preserves only exact, boundary-matched refusal evidence.
// Nil, generic cancellation, and wrapped/joined errors supply no proof here.
// This is not permission to abandon the obligation; the caller must select
// the existing business policy for that specific write.
func LegacyWriteResult(boundary LegacyWriteBoundary, err error) conversation.StorageResult {
	proof := conversation.OutcomeUnknown
	switch e := err.(type) {
	case *conversation.TurnWriteRefused:
		if e != nil && boundary == LegacyTurnAppend {
			proof = conversation.OutcomeNotEntered
		}
	case *conversation.NotificationWriteRefused:
		if e != nil && boundary == LegacyNotificationAck {
			proof = conversation.OutcomeNotEntered
		}
	case *conversation.CompactionWriteRefused:
		if e != nil && boundary == LegacyCompactionSave {
			proof = conversation.OutcomeNotEntered
		}
	}
	return conversation.NewStorageResult(proof, err)
}

// LegacyTaskFinishResult adapts FinishTask's applied bit. False does not
// distinguish a rejected transition from an authoritative duplicate.
func LegacyTaskFinishResult(applied bool, err error) conversation.StorageResult {
	return TaskFinishResult(conversation.TaskFinishOutcome{Applied: applied}, err)
}

// TaskFinishResult adapts the optional TaskOutcomeStore contract. An error
// overrides either bit (including a lost commit acknowledgement on a no-op).
func TaskFinishResult(outcome conversation.TaskFinishOutcome, err error) conversation.StorageResult {
	proof := conversation.OutcomeUnknown
	if err == nil {
		switch {
		case outcome.Applied && !outcome.AlreadyTerminal:
			proof = conversation.OutcomeCommitted
		case outcome.AlreadyTerminal && !outcome.Applied:
			proof = conversation.OutcomeNoOp
		}
	}
	return conversation.NewStorageResult(proof, err)
}
