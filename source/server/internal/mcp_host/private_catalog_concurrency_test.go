//go:build darwin || linux

package mcphost

import (
	"context"
	"net/http"
	"sync/atomic"
	"testing"
	"time"

	"cercano/source/server/internal/agenttools"
)

type catalogCountingNetwork struct {
	base  http.RoundTripper
	calls *atomic.Int32
}

func (n catalogCountingNetwork) RoundTrip(r *http.Request) (*http.Response, error) {
	n.calls.Add(1)
	return n.base.RoundTrip(r)
}

func TestPrivateCatalogCanceledCapturedHandle(t *testing.T) {
	for _, mode := range []string{"generation", "caller"} {
		t.Run(mode, func(t *testing.T) {
			ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
			defer cancel()
			root := privateTestRoot(t)
			cfg := privateTestConfig(t, root, "normal")
			original := cfg.Resolver
			var admissions, network atomic.Int32
			cfg.Resolver = func(ctx context.Context, a PrivateAttempt) (PrivateAdmission, error) {
				admissions.Add(1)
				return original(ctx, a)
			}
			owner, err := StartOwnedPrivateHTTP(ctx, cfg)
			if err != nil {
				t.Fatal(err)
			}
			defer func() {
				cancel()
				select {
				case <-owner.Done():
				case <-time.After(3 * time.Second):
					t.Error("child did not join")
				}
			}()
			// Count actual network dispatches below credential admission, not just errors.
			tr := owner.client.Transport.(*privateTransport)
			tr.credentials.network = catalogCountingNetwork{tr.credentials.network, &network}
			reg := agenttools.NewRegistry()
			catalog, err := AttachPrivateCatalog(ctx, owner, reg, []string{"echo"})
			if err != nil {
				t.Fatal(err)
			}
			defer catalog.Close()
			tools := reg.All()
			if len(tools) != 1 {
				t.Fatal("missing catalog")
			}
			captured := tools[0]
			if _, err := captured.Execute(ctx, []byte(`{"text":"control"}`)); err != nil {
				t.Fatal(err)
			}
			beforeAdmissions, beforeNetwork := admissions.Load(), network.Load()
			if beforeAdmissions == 0 || beforeNetwork == 0 {
				t.Fatal("control did not reach child")
			}
			call, cancelCall := context.WithCancel(context.Background())
			defer cancelCall()
			if mode == "generation" {
				cancel()
			} else {
				if err := ctx.Err(); err != nil {
					t.Fatalf("caller-only cancellation requires a live generation: %v", err)
				}
				cancelCall()
			}
			// Deliberately BEFORE explicit catalog.Close; registry still holds the tool.
			if len(reg.All()) != 1 {
				t.Fatal("test lost captured-handle precondition")
			}
			done := make(chan error, 1)
			go func() { _, err := captured.Execute(call, []byte(`{"text":"must-not-run"}`)); done <- err }()
			select {
			case err := <-done:
				if err == nil {
					t.Fatal("canceled handle succeeded")
				}
			case <-time.After(2 * time.Second):
				t.Fatal("captured call did not join")
			}
			if mode == "caller" && ctx.Err() != nil {
				t.Fatal("generation expired during caller-only cancellation assertion")
			}
			if admissions.Load() != beforeAdmissions || network.Load() != beforeNetwork {
				t.Fatal("canceled handle admitted or dispatched a child request")
			}
			catalog.Close()
			cancel()
			select {
			case <-owner.Done():
			case <-time.After(3 * time.Second):
				t.Fatal("child cleanup timeout")
			}
			if len(reg.All()) != 0 {
				t.Fatal("catalog retained")
			}
			assertPrivateClean(t, root)
		})
	}
}
