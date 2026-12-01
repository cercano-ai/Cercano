package broker

import (
	"context"
	"time"
)

// FailureDiagnostic is first-cause evidence, not permission to release a ticket.
// Mutation describes the failing operation only, not other writes in the pass.
// IDs must be internally generated operation IDs, never input or error strings.
type FailureDiagnostic struct {
	At                   time.Time
	Phase                FailurePhase
	Category             FailureCause
	AuxiliaryOperationID string
	Mutation             MutationOutcome
}
type FailurePhase string

const (
	PhaseNotificationAck     FailurePhase = "notification_ack"
	PhaseUnknown             FailurePhase = "unknown"
	PhaseRegistration        FailurePhase = "registration"
	PhaseReadTurns           FailurePhase = "read_turns"
	PhaseReadState           FailurePhase = "read_state"
	PhaseInference           FailurePhase = "inference"
	PhaseAdvance             FailurePhase = "advance"
	PhaseSave                FailurePhase = "save_compaction"
	PhaseElision             FailurePhase = "elision"
	PhasePersistenceCallback FailurePhase = "persistence_callback"
)

type MutationOutcome string

const (
	MutationUnknown            MutationOutcome = "unknown"
	MutationNeverEntered       MutationOutcome = "never_entered"
	MutationAttemptedUncertain MutationOutcome = "attempted_uncertain"
	MutationVerified           MutationOutcome = "verified_checkpoint"
	MutationAcknowledged       MutationOutcome = "acknowledged"
)

func safeDiagnostic(d FailureDiagnostic) FailureDiagnostic {
	switch d.Phase {
	case PhaseNotificationAck, PhaseRegistration, PhaseReadTurns, PhaseReadState, PhaseInference, PhaseAdvance, PhaseSave, PhaseElision, PhasePersistenceCallback:
	default:
		d.Phase = PhaseUnknown
	}
	switch d.Mutation {
	case MutationNeverEntered, MutationAttemptedUncertain, MutationAcknowledged, MutationVerified:
	default:
		d.Mutation = MutationUnknown
	}
	// Internal accounting IDs are short ASCII tokens. Reject malformed metadata
	// rather than truncating potential content into a diagnostic field.
	if len(d.AuxiliaryOperationID) > 128 {
		d.AuxiliaryOperationID = ""
	}
	for _, c := range d.AuxiliaryOperationID {
		if !(c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c >= '0' && c <= '9' || c == '-') {
			d.AuxiliaryOperationID = ""
			break
		}
	}
	d.Category = SafeFailureCause(d.Category)
	return d
}

// RecordFailure records provenance without changing completion/admission behavior.
// The first record survives reconciliation and subsequent failures unchanged.
func (t *WorkTicket) RecordFailure(d FailureDiagnostic) {
	t.a.mu.Lock()
	defer t.a.mu.Unlock()
	if t.done || !t.diagnostic.FirstFailure.At.IsZero() {
		return
	}
	d.At = time.Now().UTC()
	t.diagnostic.FirstFailure = safeDiagnostic(d)
}

type failureRecorderKey struct{}

func WithFailureRecorder(ctx context.Context, record func(FailureDiagnostic)) context.Context {
	return context.WithValue(ctx, failureRecorderKey{}, record)
}
func ReportFailure(ctx context.Context, d FailureDiagnostic) {
	if record, ok := ctx.Value(failureRecorderKey{}).(func(FailureDiagnostic)); ok {
		record(d)
	}
}
