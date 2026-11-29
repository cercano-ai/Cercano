package googleworkspace

import (
	"context"
	"errors"
	"os"
	"sync"
	"testing"
	"time"

	"cercano/source/server/internal/agenttools"
	"cercano/source/server/internal/secrets"
)

// A cooperative credential boundary, not a claim that native keychain calls can
// be interrupted. Later snapshots support the disconnect that follows startup.
type cancellationSnapshotStore struct {
	*lifecycleStore
	once    sync.Once
	entered chan context.Context
}

func (s *cancellationSnapshotStore) CredentialSnapshot(ctx context.Context, key string) (secrets.CredentialSnapshot, error) {
	first := false
	s.once.Do(func() { first = true })
	if first {
		s.entered <- ctx
		<-ctx.Done()
		return secrets.CredentialSnapshot{}, ctx.Err()
	}
	return s.lifecycleStore.CredentialSnapshot(ctx, key)
}
func cancellationLifecycle(t *testing.T) (*Lifecycle, *cancellationSnapshotStore) {
	t.Helper()
	executable, err := os.Executable()
	if err != nil {
		t.Fatal(err)
	}
	s := &cancellationSnapshotStore{lifecycleStore: &lifecycleStore{Store: secrets.NewMemory(), revision: "r"}, entered: make(chan context.Context, 1)}
	l := NewLifecycle(context.Background(), enabledConfig(), secrets.Options{}, LifecycleDependencies{
		OpenStore:    func(context.Context, string, secrets.Options) (secrets.Store, error) { return s, nil },
		OpenBrowser:  func(context.Context, string) error { return errors.New("offline browser stop") },
		PrivateTools: &PrivateToolRuntime{Root: t.TempDir(), Executable: executable, Registry: agenttools.NewRegistry(), ToolScopes: map[string][]string{"echo": {"openid"}}},
	})
	t.Cleanup(l.Close)
	return l, s
}
func awaitCancellationResult(t *testing.T, done <-chan error) error {
	t.Helper()
	select {
	case err := <-done:
		return err
	case <-time.After(3 * time.Second):
		t.Fatal("operation did not drain")
		return nil
	}
}
func TestPrivateApplicationInitialAdmissionCancellation(t *testing.T) {
	for _, cause := range []string{"disconnect", "reconnect", "fence", "parent"} {
		t.Run(cause, func(t *testing.T) {
			l, s := cancellationLifecycle(t)
			parent, cancel := context.WithTimeout(context.Background(), time.Minute)
			defer cancel()
			started := make(chan error, 1)
			go func() { started <- l.StartPrivateTools(parent) }()
			var admission context.Context
			select {
			case admission = <-s.entered:
			case <-time.After(3 * time.Second):
				t.Fatal("no initial admission")
			}
			if deadline, ok := admission.Deadline(); !ok || deadline.IsZero() {
				t.Fatal("lost parent deadline")
			}
			control := make(chan error, 1)
			switch cause {
			case "disconnect":
				go func() { control <- l.Disconnect(context.Background()) }()
			case "reconnect":
				go func() { control <- l.Connect(context.Background()) }()
			case "fence":
				l.Fence()
			case "parent":
				cancel()
			}
			if err := awaitCancellationResult(t, started); !errors.Is(err, context.Canceled) {
				t.Fatalf("startup: %v", err)
			}
			if cause == "disconnect" || cause == "reconnect" {
				err := awaitCancellationResult(t, control)
				if cause == "disconnect" && err != nil {
					t.Fatalf("disconnect: %v", err)
				}
				if cause == "reconnect" && (err == nil || errors.Is(err, context.Canceled)) {
					t.Fatalf("reconnect did not reach offline browser: %v", err)
				}
			}
			closed := make(chan error, 1)
			go func() { l.Close(); closed <- nil }()
			awaitCancellationResult(t, closed)
			if l.PrivateToolsState() == "ready" || len(l.runtime.Registry.All()) != 0 {
				t.Fatal("late catalog/readiness")
			}
			l.toolsMu.Lock()
			g := l.tools
			l.toolsMu.Unlock()
			select {
			case <-g.done:
			default:
				t.Fatal("generation not drained")
			}
		})
	}
}

func TestLifecycleQueuedControlDeadlineAndFence(t *testing.T) {
	// A real login holds serialization while a cooperative browser waits. All
	// three queued operations must honor their own deadlines, not cancel login.
	l, _ := cancellationLifecycle(t)
	opened := make(chan struct{})
	l.browser = func(ctx context.Context, _ string) error { close(opened); <-ctx.Done(); return ctx.Err() }
	active := make(chan error, 1)
	go func() { active <- l.Connect(context.Background()) }()
	select {
	case <-opened:
	case <-time.After(3 * time.Second):
		t.Fatal("browser not entered")
	}
	for name, op := range map[string]func(context.Context) error{"connect": l.Connect, "disconnect": l.Disconnect, "start": l.StartPrivateTools} {
		t.Run(name, func(t *testing.T) {
			ctx, cancel := context.WithTimeout(context.Background(), 30*time.Millisecond)
			defer cancel()
			result := make(chan error, 1)
			go func() { result <- op(ctx) }()
			if err := awaitCancellationResult(t, result); !errors.Is(err, context.DeadlineExceeded) {
				t.Fatalf("queued: %v", err)
			}
		})
	}
	select {
	case err := <-active:
		t.Fatalf("queued operations interrupted login: %v", err)
	default:
	}
	// Also drain an unbounded waiter when fencing the lifecycle.
	queued := make(chan error, 1)
	go func() { queued <- l.Disconnect(context.Background()) }()
	l.Fence()
	if err := awaitCancellationResult(t, queued); err == nil {
		t.Fatal("queued operation escaped fence")
	}
	if err := awaitCancellationResult(t, active); !errors.Is(err, context.Canceled) {
		t.Fatal(err)
	}
	closed := make(chan error, 1)
	go func() { l.Close(); closed <- nil }()
	awaitCancellationResult(t, closed)
}
