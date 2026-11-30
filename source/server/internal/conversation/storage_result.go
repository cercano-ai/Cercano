package conversation

// MutationEvidence describes one storage operation, never a whole turn. Only
// the implementation that observes its transaction may supply positive proof.
// It conveys neither authority to write nor permission to abandon required work.
type MutationEvidence uint8

const (
	OutcomeUnknown    MutationEvidence = iota // Includes missing evidence and ambiguous commit acknowledgements.
	OutcomeNotEntered                         // Refused before mutation entry.
	OutcomeCommitted                          // Commit acknowledged.
	OutcomeNoOp                               // Validated authoritative no-op; any required transaction completed.
	OutcomeRolledBack                         // The transaction was positively verified rolled back.
)

// StorageResult keeps the caller's error unchanged. For example, cancellation
// before mutation and cancellation after losing the commit acknowledgement can
// return the same error but require different accounting. Its zero value supplies
// no proof, even though Err is nil.
type StorageResult struct {
	evidence MutationEvidence
	Err      error
}

// NewStorageResult records a storage boundary's finding. An unrecognized value
// cannot become positive evidence when passed through an adapter.
func NewStorageResult(e MutationEvidence, err error) StorageResult {
	switch e {
	case OutcomeNotEntered, OutcomeCommitted, OutcomeNoOp, OutcomeRolledBack:
	default:
		e = OutcomeUnknown
	}
	return StorageResult{evidence: e, Err: err}
}

func (r StorageResult) Evidence() MutationEvidence { return r.evidence }
