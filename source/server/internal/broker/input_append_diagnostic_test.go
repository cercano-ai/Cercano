package broker

import (
	"context"
	"testing"

	"cercano/source/server/internal/conversation"
)

func TestScopedInputAppendFirstReporter(t *testing.T) {
	for _, tc := range []struct {
		name    string
		earlier bool
		want    FailureCause
	}{{"input", false, CauseTurnWrite}, {"independent-first", true, CauseUnknown}} {
		t.Run(tc.name, func(t *testing.T) {
			a, o := fixtureAdmission(t)
			ticket, s := newTestScope(t, a, o)
			var events []DiagnosticEvent
			a.SetDiagnosticObserver(func(e DiagnosticEvent) { events = append(events, e) })
			var earlier TicketDiagnostic
			unknown := conversation.NewStorageResult(conversation.OutcomeUnknown, context.Canceled)
			if tc.earlier {
				w, err := s.RegisterWrite(conversation.RequireWrite)
				mustOK(t, err)
				mustOK(t, w.Record(unknown))
				earlier = ticket.Diagnostic()
			}
			input, err := s.RegisterWrite(conversation.AbandonCanceledInput)
			mustOK(t, err)
			mustOK(t, input.Record(unknown))
			// Observe the first scoped event before the outer persistence callback reports.
			if len(events) != 1 || events[0].Ticket == nil {
				t.Fatalf("first uncertainty events: %+v", events)
			}
			first := events[0].Ticket
			if first.FirstFailure.Category != tc.want || first.FirstFailure.Mutation != MutationUnknown || first.FirstUnresolvedReason != tc.want || first.FirstUnresolvedSource == "" {
				t.Errorf("first scoped reporter: %+v", first)
			}
			ticket.RecordFailure(FailureDiagnostic{Phase: PhasePersistenceCallback, Category: CauseTurnWrite})
			mustOK(t, s.Finalize(context.Canceled))
			d := ticket.Diagnostic()
			wantWrites := 1
			if tc.earlier {
				wantWrites++
				if earlier.FirstFailure != d.FirstFailure || earlier.FirstUnresolvedSource != d.FirstUnresolvedSource {
					t.Errorf("independent first provenance changed: %+v -> %+v", earlier, d)
				}
			}
			if d.FirstFailure != first.FirstFailure || d.FirstUnresolvedReason != tc.want || !d.Unresolved || d.Scope.UnknownWrites != wantWrites || !d.Scope.Sealed {
				t.Errorf("sealed diagnostic: %+v", d)
			}
			c, err := a.ForceCloseOwner(o)
			mustOK(t, err)
			wantErr(t, c.Relinquished(), ErrAdmissionBusy)
		})
	}
}
