package service

import (
	"bytes"
	"context"
	"errors"
	"io"
	"net"
	"os"
	"os/exec"
	"path/filepath"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	pb "cercano/source/computeruse/gen/development"
	"cercano/source/computeruse/internal/broker"
	"cercano/source/computeruse/payloads"
	"google.golang.org/grpc"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/credentials/insecure"
	"google.golang.org/grpc/status"
)

// Fake trusted composition only: two fixed resolvers, not wire-selected authority.
func TestDotNetTwoClientUnixIsolationAndFirstExit(t *testing.T) {
	dll := os.Getenv("COMPUTERUSE_INTEROP_DLL")
	if dll == "" {
		t.Skip("explicit offline interop gate requires COMPUTERUSE_INTEROP_DLL")
	}
	if !filepath.IsAbs(dll) {
		t.Fatal("DLL must be absolute")
	}
	if _, err := os.Stat(dll); err != nil {
		t.Fatal(err)
	}
	dotnet := os.Getenv("COMPUTERUSE_INTEROP_DOTNET")
	if dotnet == "" {
		t.Fatal("preinstalled dotnet required")
	}
	dir, err := os.MkdirTemp("/tmp", "cu-c-")
	if err != nil {
		t.Fatal(err)
	}
	defer os.RemoveAll(dir)
	ctx, cancel := context.WithTimeout(context.Background(), 40*time.Second)
	defer cancel()
	entered := make(chan string, 3)
	releaseFirst, releaseSecond := make(chan struct{}), make(chan struct{})
	// Cancellation releases every backend barrier on all failure paths.
	var count atomic.Int32
	clock := &coexistenceRuntime{now: time.Unix(1000, 0)}
	_, core, a := setupCoexistence(t, clock, func(call context.Context, r broker.Request) ([]byte, error) {
		count.Add(1)
		var release <-chan struct{}
		var payload []byte
		switch r.Target {
		case "A-first":
			release, payload = releaseFirst, []byte{65, 0, 255}
		case "B-first":
			release, payload = releaseFirst, []byte{66, 0, 254}
		case "B-second":
			release, payload = releaseSecond, []byte{66, 2, 253}
		case "B-fresh":
			return []byte{66, 3, 252}, nil
		default:
			return nil, errors.New("unexpected redispatch")
		}
		select {
		case entered <- r.Target:
		case <-ctx.Done():
			return nil, ctx.Err()
		}
		select {
		case <-release:
			return payload, nil
		case <-ctx.Done():
			return nil, ctx.Err()
		case <-call.Done():
			return nil, call.Err()
		}
	}, 16, time.Minute)
	if err := core.SetLifecycleBlockers(broker.LifecycleBlockers{HelpersQuiescent: true}); err != nil {
		t.Fatal(err)
	}
	b, err := core.Attach([32]byte{2}, trusted(), development(t))
	if err != nil {
		t.Fatal(err)
	}
	defer core.Detach(b)
	paths := make([]string, 0, 2)
	for i, attachment := range []*broker.Attachment{a, b} {
		path := filepath.Join(dir, string(rune('a'+i)))
		listener, e := net.Listen("unix", path)
		if e != nil {
			t.Fatal(e)
		}
		if e = os.Chmod(path, 0600); e != nil {
			listener.Close()
			t.Fatal(e)
		}
		adapter, e := New(core, func(context.Context) (*broker.Attachment, error) { return attachment, nil }, Config{MaxTargetBytes: 16})
		if e != nil {
			listener.Close()
			t.Fatal(e)
		}
		server := grpc.NewServer()
		pb.RegisterDevelopmentObservationServiceServer(server, adapter)
		done := make(chan error, 1)
		go func() { done <- server.Serve(listener) }()
		defer func() {
			server.Stop()
			listener.Close()
			select {
			case <-done:
			case <-time.After(3 * time.Second):
				t.Error("Serve timeout")
			}
		}()
		paths = append(paths, path)
	}
	conn, err := grpc.NewClient("passthrough:///private", grpc.WithTransportCredentials(insecure.NewCredentials()), grpc.WithContextDialer(func(c context.Context, _ string) (net.Conn, error) {
		return (&net.Dialer{}).DialContext(c, "unix", paths[1])
	}))
	if err != nil {
		t.Fatal(err)
	}
	defer conn.Close()
	client := pb.NewDevelopmentObservationServiceClient(conn)
	// Owned file stdio; EOF is protocol evidence, NOT process-exit evidence.
	rr, rw, err := os.Pipe()
	if err != nil {
		t.Fatal(err)
	}
	defer rr.Close()
	defer rw.Close()
	sr, sw, err := os.Pipe()
	if err != nil {
		t.Fatal(err)
	}
	defer sr.Close()
	defer sw.Close()
	stderr, err := os.Create(filepath.Join(dir, "stderr"))
	if err != nil {
		t.Fatal(err)
	}
	defer stderr.Close()
	cmd := exec.Command(dotnet, dll, "coexistence", paths[0])
	cmd.Stdin, cmd.Stdout, cmd.Stderr = sr, rw, stderr
	child, startErr := startCoexistenceChild(cmd)
	defer func() {
		cancel()
		if child != nil {
			if e := child.cleanup(3 * time.Second); e != nil {
				t.Error(e)
			}
		}
		if t.Failed() {
			data, _ := os.ReadFile(stderr.Name())
			t.Logf("child stderr: %s", data)
		}
	}()
	if startErr != nil {
		t.Fatal(startErr)
	}
	rw.Close()
	sr.Close()
	if err = rr.SetReadDeadline(time.Now().Add(35 * time.Second)); err != nil {
		t.Fatal(err)
	}
	if err = sw.SetWriteDeadline(time.Now().Add(35 * time.Second)); err != nil {
		t.Fatal(err)
	}
	marker := func(want byte) {
		t.Helper()
		var p [1]byte
		if _, e := io.ReadFull(rr, p[:]); e != nil || p[0] != want {
			t.Fatalf("marker %q: %q %v", want, p, e)
		}
	}
	type result struct {
		status *pb.OperationStatus
		err    error
	}
	var requests sync.WaitGroup
	joinRequests := func() bool {
		joined := make(chan struct{})
		go func() { requests.Wait(); close(joined) }()
		select {
		case <-joined:
			return true
		case <-time.After(3 * time.Second):
			return false
		}
	}
	defer func() {
		cancel()
		if !joinRequests() {
			t.Error("owned Observe requests failed to join")
		}
	}()
	observe := func(n byte, target string) <-chan result {
		done := make(chan result, 1)
		requests.Add(1)
		go func() {
			defer requests.Done()
			s, e := client.Observe(ctx, &pb.ObserveRequest{OperationId: id(n), Target: target})
			done <- result{s, e}
		}()
		return done
	}
	await := func(done <-chan result) {
		t.Helper()
		select {
		case r := <-done:
			if r.err != nil || r.status.GetStatus() != pb.ObservationStatus_OBSERVATION_STATUS_OBSERVED {
				t.Fatalf("observe: %v %v", r.status, r.err)
			}
		case <-ctx.Done():
			t.Fatal(ctx.Err())
		}
	}
	entry := func() string {
		t.Helper()
		select {
		case target := <-entered:
			return target
		case <-ctx.Done():
			t.Fatal(ctx.Err())
			return ""
		}
	}
	first := observe(1, "B-first")
	seen := map[string]bool{entry(): true}
	seen[entry()] = true
	if !seen["A-first"] || !seen["B-first"] {
		t.Fatal("both clients did not enter")
	}
	close(releaseFirst)
	await(first)
	marker('R') // A has fetched, replayed, ACKed twice, checked its fence and missing payload.
	fetch := func(n byte, want []byte) {
		t.Helper()
		p, e := client.Fetch(ctx, &pb.OperationRequest{OperationId: id(n)})
		if e != nil || !bytes.Equal(p.GetEnvelope(), want) {
			t.Fatalf("payload mismatch: %v", e)
		}
	}
	replay := func() {
		t.Helper()
		s, e := client.Observe(ctx, &pb.ObserveRequest{OperationId: id(1), Target: "B-replay"})
		if e != nil || s.GetStatus() != pb.ObservationStatus_OBSERVATION_STATUS_OBSERVED {
			t.Fatalf("B replay: %v %v", s, e)
		}
	}
	fetch(1, []byte{66, 0, 254})
	replay()
	fetch(1, []byte{66, 0, 254})
	if count.Load() != 2 {
		t.Fatal("same-ID replay redispatched")
	}
	second := observe(2, "B-second")
	if entry() != "B-second" {
		t.Fatal("second barrier")
	}
	if _, err = sw.Write([]byte{'F'}); err != nil {
		t.Fatal(err)
	}
	marker('X')
	var extra [1]byte
	if n, e := rr.Read(extra[:]); n != 0 || e != io.EOF {
		t.Fatalf("child exit EOF: %d %v", n, e)
	}
	// Observe kernel exit independently of EOF, then final signal before the sole
	// reap. A timeout unwinds to bounded cleanup; never Wait on a live child.
	if err = child.observeExit(3 * time.Second); err != nil {
		t.Fatal(err)
	}
	if err = child.finalSignal(); err != nil {
		t.Fatal(err)
	}
	err = child.reap()
	if err != nil {
		t.Fatalf("child Wait: %v", err)
	}
	// Explicit test-owned detach, NOT an automatic transport-disconnect policy.
	if err = core.Detach(a); err != nil {
		t.Fatal(err)
	}
	s, err := client.GetStatus(ctx, &pb.OperationRequest{OperationId: id(2)})
	if err != nil || s.GetStatus() != pb.ObservationStatus_OBSERVATION_STATUS_DISPATCHED {
		t.Fatalf("B blocked status: %v %v", s, err)
	}
	clock.advance(time.Second) // exceed idle threshold while B is attached/executing
	if drain, e := core.TryBeginIdleDrain(time.Second); e != nil || drain {
		t.Fatalf("idle drain: %v %v", drain, e)
	}
	fetch(1, []byte{66, 0, 254})
	replay()
	close(releaseSecond)
	await(second)
	fetch(2, []byte{66, 2, 253})
	await(observe(3, "B-fresh"))
	fetch(3, []byte{66, 3, 252})
	if count.Load() != 4 {
		t.Fatalf("backend calls: %d", count.Load())
	}
	// ACK twice, then replay every B ID: statuses survive, bytes must not.
	for _, n := range []byte{1, 2, 3} {
		for i := 0; i < 2; i++ {
			if _, e := client.Acknowledge(ctx, &pb.OperationRequest{OperationId: id(n)}); e != nil {
				t.Fatal(e)
			}
		}
		st, e := client.Observe(ctx, &pb.ObserveRequest{OperationId: id(n), Target: "B-replay"})
		if e != nil || st.GetStatus() != pb.ObservationStatus_OBSERVATION_STATUS_OBSERVED {
			t.Fatalf("post-ACK replay: %v %v", st, e)
		}
		if _, e = client.Fetch(ctx, &pb.OperationRequest{OperationId: id(n)}); status.Code(e) != codes.NotFound {
			t.Fatalf("payload resurrection: %v", e)
		}
	}
	if count.Load() != 4 {
		t.Fatal("post-ACK replay redispatched")
	}
	// All owned calls complete before detach. With helpers explicitly quiet,
	// B alone must still block idle eligibility, even with no execution left.
	if !joinRequests() {
		t.Fatal("owned Observe requests failed to join before B detach")
	}
	clock.advance(time.Second)
	if drain, e := core.TryBeginIdleDrain(time.Second); e != nil || drain {
		t.Fatalf("attached B drain: %v %v", drain, e)
	}
	if e := core.Detach(b); e != nil {
		t.Fatal(e)
	}
	if drain, e := core.TryBeginIdleDrain(time.Second); e != nil || drain {
		t.Fatalf("detach must start a fresh idle interval: %v %v", drain, e)
	}
	clock.advance(time.Second)
	if drain, e := core.TryBeginIdleDrain(time.Second); e != nil || !drain {
		t.Fatalf("controlled idle boundary: %v %v", drain, e)
	}
	t.Log("Go/.NET two-client isolation and first exit PASS (fake authority; explicit detach)")
}

// Memory-only controlled scheduler: no sleeps and no production policy changes.
type coexistenceRuntime struct {
	mu     sync.Mutex
	now    time.Time
	timers []*coexistenceTimer
}
type coexistenceTimer struct {
	clock   *coexistenceRuntime
	at      time.Time
	f       func()
	stopped bool
}

func (r *coexistenceRuntime) Now() time.Time { r.mu.Lock(); defer r.mu.Unlock(); return r.now }
func (r *coexistenceRuntime) AfterFunc(d time.Duration, f func()) payloads.Timer {
	r.mu.Lock()
	defer r.mu.Unlock()
	timer := &coexistenceTimer{clock: r, at: r.now.Add(d), f: f}
	r.timers = append(r.timers, timer)
	return timer
}
func (t *coexistenceTimer) Stop() bool {
	t.clock.mu.Lock()
	defer t.clock.mu.Unlock()
	was := !t.stopped
	t.stopped = true
	return was
}
func (r *coexistenceRuntime) advance(d time.Duration) {
	r.mu.Lock()
	r.now = r.now.Add(d)
	var due []func()
	for _, t := range r.timers {
		if !t.stopped && !t.at.After(r.now) {
			t.stopped = true
			due = append(due, t.f)
		}
	}
	r.mu.Unlock()
	for _, f := range due {
		f()
	}
}
func setupCoexistence(t *testing.T, clock *coexistenceRuntime, f backendFunc, capacity int, ttl time.Duration) (pb.DevelopmentObservationServiceServer, *broker.Core, *broker.Attachment) {
	t.Helper()
	store, e := payloads.New(payloads.Limits{MaxPayloadBytes: 1024, MaxClientBytes: 2048, MaxTotalBytes: 4096, MaxClientEntries: 10, MaxTotalEntries: 20}, ttl, clock)
	if e != nil {
		t.Fatal(e)
	}
	t.Cleanup(func() { _ = store.Close() })
	core, e := broker.NewWithRuntime(broker.Limits{Attachments: 8, Operations: capacity, OperationsPerAttachment: capacity, DetailRetention: time.Minute}, f, store, clock)
	if e != nil {
		t.Fatal(e)
	}
	a, e := core.Attach([32]byte{1}, trusted(), development(t))
	if e != nil {
		t.Fatal(e)
	}
	t.Cleanup(func() { _ = core.Detach(a) })
	adapter, e := New(core, resolve, Config{MaxTargetBytes: 16})
	if e != nil {
		t.Fatal(e)
	}
	return adapter, core, a
}
