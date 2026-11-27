package broker

// FailureCause identifies the originating failing branch, never SQL commit certainty.
// Only this closed vocabulary may enter ticket diagnostics; unknown is explicit.
type FailureCause string

const (
	CauseUnknown               FailureCause = "unknown"
	CauseWrite                 FailureCause = "write_callback_failed"
	CauseUsageWrite            FailureCause = "usage_write_failed"
	CauseTurnEncoding          FailureCause = "turn_encoding_failed"
	CauseTurnWrite             FailureCause = "turn_write_failed"
	CauseScheduling            FailureCause = "scheduling_failed"
	CauseExecution             FailureCause = "execution_failed"
	CausePanic                 FailureCause = "execution_panicked"
	CauseOwnerResolution       FailureCause = "owner_resolution_failed"
	CauseCutoverSignal         FailureCause = "cutover_signal_failed"
	CauseTerminalStorage       FailureCause = "terminal_storage_failed"
	CauseTerminalRejected      FailureCause = "terminal_transition_rejected"
	CauseOwnershipCommit       FailureCause = "ownership_commit_failed"
	CauseConversationCreation  FailureCause = "conversation_creation_failed"
	CauseReload                FailureCause = "reload_failed"
	CauseOwnerRegistration     FailureCause = "owner_registration_failed"
	CauseRelinquish            FailureCause = "relinquish_failed"
	CauseClosure               FailureCause = "closure_transition_failed"
	CauseCleanup               FailureCause = "cleanup_failed"
	CauseCompletionUnavailable FailureCause = "completion_unavailable"
	CauseCompletionEvidence    FailureCause = "completion_evidence_missing"
	CauseTaskLookup            FailureCause = "task_lookup_failed"
	CauseConversationLookup    FailureCause = "conversation_lookup_failed"
	CauseNotificationWrite     FailureCause = "notification_write_failed"
)

func SafeFailureCause(c FailureCause) FailureCause {
	switch c {
	case CauseUnknown, CauseWrite, CauseUsageWrite, CauseTurnEncoding, CauseTurnWrite, CauseScheduling, CauseExecution, CausePanic, CauseOwnerResolution, CauseCutoverSignal, CauseTerminalStorage, CauseTerminalRejected, CauseOwnershipCommit, CauseConversationCreation, CauseReload, CauseOwnerRegistration, CauseRelinquish, CauseClosure, CauseCleanup, CauseCompletionUnavailable, CauseCompletionEvidence, CauseTaskLookup, CauseConversationLookup, CauseNotificationWrite:
		return c
	default:
		return CauseUnknown
	}
}
