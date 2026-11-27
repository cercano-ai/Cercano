package persistence

import (
	"context"
	"encoding/json"
	"errors"
	"strings"
	"testing"
	"time"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/compactiongen"
	"cercano/source/server/internal/compactor"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/recap"
)

type causeProbeStore struct {
	recap.Store
	report func(context.Context) error
}

func (s causeProbeStore) Get(ctx context.Context, _ string) (conversation.Info, error) {
	return conversation.Info{}, s.report(ctx)
}

func TestOwnedBridgeFailureCause(t *testing.T) {
	const raw = "secret-token raw prompt /private/database.db"
	for _, bridge := range []string{"compaction", "recap"} {
		t.Run(bridge, func(t *testing.T) {
			var source string
			for _, cause := range []broker.FailureCause{broker.CauseUsageWrite, broker.CauseTurnWrite, broker.FailureCause(raw)} {
				t.Run(string(broker.SafeFailureCause(cause)), func(t *testing.T) {
					ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
					defer cancel()
					owner := broker.Owner{Conversation: "c", Host: "host", Epoch: "epoch"}
					a := broker.NewAdmission("host")
					if err := a.RegisterOwner(owner); err != nil {
						t.Fatal(err)
					}
					// Plain supported admission: no parent write-failure observer can repair provenance.
					begin := func(ctx context.Context, o broker.Owner, k broker.WorkKind) (context.Context, *broker.WorkTicket, error) {
						ticket, err := a.AdmitWork(o, k)
						return ctx, ticket, err
					}
					failure := errors.New(raw)
					report := func(ctx context.Context) error {
						ReportWriteFailure(ctx, failure, cause)
						ReportWriteFailure(ctx, errors.New("later raw failure"), broker.CauseCleanup)
						return failure
					}
					var ticket *broker.WorkTicket
					var done chan struct{}
					if bridge == "compaction" {
						g := compactiongen.New(nil, nil, compactor.Config{}, nil, 0)
						g.SetEnabled(true)
						g.SetToolElisionOnly(true)
						g.SetElideOnlyFn(func(ctx context.Context, _ string) (int, int, int, bool, error) { return 0, 0, 0, false, report(ctx) })
						defer g.Close(context.Background())
						w, err := ScheduleOwnedCompaction(ctx, g, owner, begin)
						if err != nil {
							t.Fatal(err)
						}
						ticket, done = w.Ticket, w.Done
					} else {
						g := recap.New(causeProbeStore{report: report}, nil, 0, 10)
						defer g.Close(context.Background())
						w, err := ScheduleOwnedRecap(ctx, g, owner, begin)
						if err != nil {
							t.Fatal(err)
						}
						ticket, done = w.Ticket, w.Done
					}
					select {
					case <-done:
					case <-ctx.Done():
						t.Fatal(ctx.Err())
					}
					d := ticket.Diagnostic()
					if !d.Unresolved || d.FirstUnresolvedReason != broker.SafeFailureCause(cause) {
						t.Fatalf("lost originating cause: %+v", d)
					}
					if source == "" {
						source = d.FirstUnresolvedSource
					}
					if source == "" || source != d.FirstUnresolvedSource {
						t.Fatalf("reporting site changed: %q vs %q", source, d.FirstUnresolvedSource)
					}
					if err := ticket.PersistenceFailed(broker.CausePanic); err != nil {
						t.Fatal(err)
					}
					if after := ticket.Diagnostic(); after != d {
						t.Fatalf("first cause changed: %+v -> %+v", d, after)
					}
					data, err := json.Marshal(a.Snapshot(owner))
					if err != nil {
						t.Fatal(err)
					}
					if strings.Contains(string(data), raw) || strings.Contains(string(data), "later raw failure") {
						t.Fatalf("raw data in diagnostics: %s", data)
					}
					if _, err := a.CloseOwner(owner, nil); !errors.Is(err, broker.ErrAdmissionBusy) {
						t.Fatalf("blocker lost: %v", err)
					}
				})
			}
		})
	}
}
