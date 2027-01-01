package cuabridge

import (
	"cercano/source/computeruse/authorization"
	pb "cercano/source/computeruse/gen/development"
	"cercano/source/computeruse/identity"
	"cercano/source/computeruse/internal/broker"
	"cercano/source/computeruse/internal/service"
	"cercano/source/computeruse/payloads"
	"context"
	"strings"
	"sync/atomic"
	"testing"
	"time"
)

type auth struct{ in authorization.Input }

func (a *auth) Snapshot(broker.Request) authorization.Input { return a.in }
func trusted() *auth {
	b := authorization.Binding{Client: "trusted", Installation: "local"}
	return &auth{authorization.Input{
		Authority:   authorization.Authority{State: authorization.Usable, Binding: b, EnrollmentGeneration: 1, GrantGeneration: 1},
		Consent:     authorization.Consent{State: authorization.Usable, Binding: b, DecisionID: "consent", Scopes: authorization.ApprovedDesktop, EnrollmentGeneration: 1, GrantGeneration: 1},
		Grant:       authorization.Grant{State: authorization.Usable, Binding: b, ConsentID: "consent", Scopes: authorization.ApprovedDesktop, EnrollmentGeneration: 1, GrantGeneration: 1},
		Runtime:     authorization.Runtime{Installation: "local", Session: "session", Incarnation: "runtime"},
		Attachment:  authorization.Attachment{Validated: true, Binding: b, ID: "attachment", Session: "session", Incarnation: "runtime", EnrollmentGeneration: 1, GrantGeneration: 1},
		LocalPolicy: authorization.ScreenObservation, OS: authorization.Readiness{SessionReady: true, Available: authorization.ScreenObservation}, OperationApproved: true,
	}}
}

func TestGeneratedServiceBridge(t *testing.T) {
	for _, late := range []bool{false, true} {
		t.Run(map[bool]string{false: "fetch-ack-replay", true: "detach-late"}[late], func(t *testing.T) {
			var calls atomic.Int32
			entered, release := make(chan struct{}), make(chan struct{})
			x := exchangeFunc(func(_ context.Context, n string, a []byte, m int) ([]byte, error) {
				calls.Add(1)
				if n != "get_window_state" || string(a) != exact || m != 4096 {
					t.Error("unexpected exchange")
				}
				if late {
					close(entered)
					<-release
				}
				return []byte(good), nil
			})
			bridge, e := New(x, resolver, config())
			if e != nil {
				t.Fatal(e)
			}
			store, e := payloads.New(payloads.Limits{MaxPayloadBytes: 4096, MaxClientBytes: 8192, MaxTotalBytes: 8192, MaxClientEntries: 4, MaxTotalEntries: 4}, time.Minute, nil)
			if e != nil {
				t.Fatal(e)
			}
			defer store.Close()
			core, e := broker.New(broker.Limits{Attachments: 2, Operations: 4, OperationsPerAttachment: 4, DetailRetention: time.Minute}, bridge, store)
			if e != nil {
				t.Fatal(e)
			}
			attachment, e := core.Attach([32]byte{1}, trusted(), development(t))
			if e != nil {
				t.Fatal(e)
			}
			defer core.Detach(attachment)
			server, e := service.New(core, func(context.Context) (*broker.Attachment, error) { return attachment, nil }, service.Config{MaxTargetBytes: 32})
			if e != nil {
				t.Fatal(e)
			}
			var api pb.DevelopmentObservationServiceServer = server
			id := make([]byte, 32)
			id[0] = 1
			req := &pb.ObserveRequest{OperationId: id, Target: "opaque"}
			op := &pb.OperationRequest{OperationId: id}
			ctx := context.Background()
			if late {
				done := make(chan struct{})
				go func() {
					defer close(done)
					st, err := api.Observe(ctx, req)
					if err != nil || st.GetStatus() != pb.ObservationStatus_OBSERVATION_STATUS_UNKNOWN {
						t.Error("late status")
					}
				}()
				select {
				case <-entered:
				case <-time.After(5 * time.Second):
					t.Fatal("exchange not entered")
				}
				if e := core.Detach(attachment); e != nil {
					t.Fatal(e)
				}
				close(release)
				select {
				case <-done:
				case <-time.After(5 * time.Second):
					t.Fatal("exchange not finished")
				}
				if got, e := api.Fetch(ctx, op); e == nil || got != nil {
					t.Fatal("late payload published")
				}
			} else {
				st, e := api.Observe(ctx, req)
				if e != nil || st.GetStatus() != pb.ObservationStatus_OBSERVATION_STATUS_OBSERVED {
					t.Fatal("observe")
				}
				if strings.Contains(st.String(), "secret") {
					t.Fatal("status leak")
				}
				got, e := api.Fetch(ctx, op)
				if e != nil || !strings.Contains(string(got.GetEnvelope()), "tree-secret") || strings.Contains(string(got.GetEnvelope()), "RAW-SECRET") {
					t.Fatal("fetch")
				}
				if _, e = api.Acknowledge(ctx, op); e != nil {
					t.Fatal(e)
				}
				if got, e := api.Fetch(ctx, op); e == nil || got != nil {
					t.Fatal("ACK retained payload")
				}
				req.Target = "changed"
				if _, e := api.Observe(ctx, req); e != nil {
					t.Fatal(e)
				}
			}
			if calls.Load() != 1 {
				t.Fatal("replayed exchange")
			}
		})
	}
}

// development is test-only connection metadata, not authentication.
func development(t *testing.T) *pb.DevelopmentIdentity {
	t.Helper()
	peer, err := identity.Expected()
	if err != nil {
		t.Fatal(err)
	}
	return peer
}
