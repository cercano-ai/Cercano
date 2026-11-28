package worker_test

import (
	"context"
	"net"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/conversation"
	cfgsvc "cercano/source/server/internal/hostsvc/config"
	"cercano/source/server/internal/hostsvc/providers"
	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/runner"
	"cercano/source/server/internal/secrets"
	"cercano/source/server/internal/worker"
	"cercano/source/server/pkg/config"
	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc"
	"google.golang.org/grpc/credentials/insecure"
	"google.golang.org/grpc/metadata"
	"google.golang.org/grpc/test/bufconn"
)

// Exercise the production prepared-worker prompt path through the host ledger RPC.
func TestPreparedReloadAutonomyBrief(t *testing.T) {
	dir, err := filepath.EvalSymlinks(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	if err := os.Chmod(dir, 0700); err != nil {
		t.Fatal(err)
	}
	t.Setenv("HOME", dir)
	ctx, cancel := context.WithTimeout(t.Context(), 15*time.Second)
	defer cancel()
	path := filepath.Join(dir, "conversation.db")
	store, err := conversation.Open(path)
	if err != nil {
		t.Fatal(err)
	}
	if err = store.EnsureConversation(ctx, "reload", dir, "fake-model"); err != nil {
		t.Fatal(err)
	}
	brief := `{"goal":"persisted-goal-marker","done_when":["persisted-done-marker"],"constraints":["persisted-constraint-marker"]}`
	created, err := store.CreateAutonomyRun(ctx, conversation.AutonomyRun{ConversationID: "reload", State: "running", BriefJSON: brief})
	if err != nil {
		t.Fatal(err)
	}
	if err = store.Close(); err != nil {
		t.Fatal(err)
	}
	store, err = conversation.Open(path)
	if err != nil {
		t.Fatal(err)
	}
	defer store.Close()
	loaded, err := store.GetActiveAutonomyRun(ctx, "reload")
	if err != nil {
		t.Fatal(err)
	}
	if loaded.RunID != created.RunID || loaded.BriefJSON != brief {
		t.Fatalf("reload: %+v", loaded)
	}
	p := &historyTransportProvider{requests: make([]llm.ChatRequest, 3)}
	ws := worker.NewWithFactories(func(*proto.StartTurn) (providers.Resolver, error) { return &echoResolver{prov: p}, nil }, nil, worker.WithPrepared(), worker.WithFailureLogPath(filepath.Join(dir, "failures.jsonl")), worker.WithRoutingLogPath(filepath.Join(dir, "routing.jsonl")))
	lis := bufconn.Listen(1 << 20)
	srv := grpc.NewServer()
	proto.RegisterWorkerServer(srv, ws)
	go func() { _ = srv.Serve(lis) }()
	defer srv.Stop()
	dial := func(context.Context) (*grpc.ClientConn, error) {
		return grpc.NewClient("passthrough:///brief-probe", grpc.WithContextDialer(func(ctx context.Context, _ string) (net.Conn, error) { return lis.DialContext(ctx) }), grpc.WithTransportCredentials(insecure.NewCredentials()), grpc.WithStreamInterceptor(func(ctx context.Context, desc *grpc.StreamDesc, cc *grpc.ClientConn, method string, streamer grpc.Streamer, opts ...grpc.CallOption) (grpc.ClientStream, error) {
			return streamer(metadata.AppendToOutgoingContext(ctx, "cercano-worker-host-credentials-only", "true"), desc, cc, method, opts...)
		}))
	}
	cfg := cfgsvc.New("", config.Config{LocusMode: "open_only"}, secrets.NewMemory())
	r := worker.NewWorkerRunnerWithDial(&recordingHistory{}, cfg, newTestBroker(), dial)
	r.(worker.AutonomyLedgerSetter).SetAutonomyLedger(worker.HostAutonomyLedger(store))
	profile := agent.AutonomousProfile()
	r.(worker.ProfileReaderSetter).SetProfileReader(func(string) agent.Profile { return profile })
	for _, tc := range []struct {
		name, state, goal, blocker, conv string
		manual, want                     bool
	}{
		{name: "reloaded", state: "running", goal: "persisted-goal-marker", conv: "reload", want: true},
		{name: "revised", state: "running", goal: "revised-goal-marker", conv: "reload", want: true},
		{name: "blocked context not resume", state: "running", goal: "blocked-goal-marker", blocker: `{"reason":"need user"}`, conv: "reload", want: true},
		{name: "review pending context not resume", state: "review_pending", goal: "review-goal-marker", conv: "reload", want: true},
		{name: "manual profile preserved", state: "running", goal: "manual-goal-marker", conv: "reload", manual: true, want: true},
		{name: "completed", state: "completed", goal: "completed-goal-marker", conv: "reload"},
		{name: "abandoned", state: "abandoned", goal: "abandoned-goal-marker", conv: "reload"},
		{name: "conversation isolation", state: "running", goal: "other-goal-marker", conv: "other"},
	} {
		t.Run(tc.name, func(t *testing.T) {
			loaded.State, loaded.BlockerJSON = tc.state, tc.blocker
			loaded.BriefJSON = `{"goal":"` + tc.goal + `","done_when":["persisted-done-marker"],"constraints":["persisted-constraint-marker"]}`
			if err := store.UpdateAutonomyRun(ctx, loaded); err != nil {
				t.Fatal(err)
			}
			profile = agent.AutonomousProfile()
			if tc.manual {
				profile = agent.PlanProfile()
			}
			p.mu.Lock()
			p.requests = make([]llm.ChatRequest, 3)
			p.mu.Unlock()
			_, err = r.RunTurn(ctx, runner.Request{ConversationID: tc.conv, Input: "continue the approved work", WorkDir: dir}, &sinkCollector{}, nil, nil)
			if err != nil {
				t.Fatal(err)
			}
			p.mu.Lock()
			defer p.mu.Unlock()
			if len(p.requests) != 4 {
				t.Fatalf("requests=%d; context must not initiate another turn", len(p.requests))
			}
			system := p.requests[3].System
			for _, marker := range []string{tc.goal, "persisted-done-marker", "persisted-constraint-marker"} {
				wantCount := 0
				if tc.want {
					wantCount = 1
				}
				if got := strings.Count(system, marker); got != wantCount {
					t.Errorf("%s count=%d want=%d", marker, got, wantCount)
				}
			}
			if tc.goal != "persisted-goal-marker" && strings.Contains(system, "persisted-goal-marker") {
				t.Error("stale brief")
			}
			if tc.manual && profile.Name != agent.PlanProfile().Name {
				t.Error("context changed manual profile")
			}
			persisted, err := store.GetLatestAutonomyRun(ctx, "reload")
			if err != nil {
				t.Fatal(err)
			}
			if persisted.State != tc.state || persisted.BlockerJSON != tc.blocker {
				t.Fatalf("context mutated authority: %+v", persisted)
			}
		})
	}
}
