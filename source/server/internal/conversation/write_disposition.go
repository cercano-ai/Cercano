package conversation

// WritePolicy is selected when a producer registers an obligation, not after
// seeing a failed attempt. It describes business policy, not storage proof.
type WritePolicy uint8

const (
	// RequireWrite is the default for required durable results and downstream
	// writes. A proven refusal or rollback still needs a successful retry.
	RequireWrite WritePolicy = iota
	// AbandonBeforeEntry preserves existing proven pre-entry refusal paths:
	// canceled user input, interrupted notification acknowledgement, and a
	// refused auxiliary write where already permitted. It does not cover a
	// required assistant append, task result, or a rolled-back notification
	// write. Leaving an acknowledgement undone leaves pending/claimed intact.
	AbandonBeforeEntry
	// AbandonIfNotApplied is for explicitly best-effort obligations where
	// business policy allows dropping an attempt even after proven rollback.
	// This is not a default for recap, compaction, or follow-up writes.
	AbandonIfNotApplied
	// AbandonCanceledInput admits only the exact pre-transaction cancellation refusal.
	AbandonCanceledInput
	// AbandonRefusedCheckpoint preserves the exact owned-checkpoint refusal exception.
	AbandonRefusedCheckpoint
)

// WriteDisposition describes the obligation after an attempt. It is independent
// of the attempt's error and of whether any execution or callback has joined.
type WriteDisposition uint8

const (
	WritePending WriteDisposition = iota
	WriteFulfilled
	WriteAbandoned
	WriteUncertain
)

func (p WritePolicy) Disposition(r StorageResult) WriteDisposition {
	switch r.Evidence() {
	case OutcomeCommitted, OutcomeNoOp:
		return WriteFulfilled
	case OutcomeNotEntered:
		if refused, ok := r.Err.(*TurnWriteRefused); p == AbandonCanceledInput && ok && refused != nil {
			return WriteAbandoned
		}
		if refused, ok := r.Err.(*CompactionWriteRefused); p == AbandonRefusedCheckpoint && ok && refused != nil {
			return WriteAbandoned
		}
		if p == AbandonBeforeEntry || p == AbandonIfNotApplied {
			return WriteAbandoned
		}
	case OutcomeRolledBack:
		if p == AbandonIfNotApplied {
			return WriteAbandoned
		}
	default:
		return WriteUncertain
	}
	return WritePending
}
