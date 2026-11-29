package googleworkspace

import (
	"context"
	"errors"
	"net/http"
	"sync"
	"time"

	"cercano/source/server/internal/secrets"
	"cercano/source/server/internal/workadmission"
	"cercano/source/server/pkg/config"
)

var ErrStopped = errors.New("Google Workspace lifecycle stopped")
var ErrSetupRequired = errors.New("Google Workspace setup required; inspect lifecycle status")

// LifecycleDependencies are invocation-local offline seams. Production supplies
// only OpenGoogleStore; it must never pass a raw native Google writer.
type LifecycleDependencies struct {
	OpenStore   func(context.Context, string, secrets.Options) (secrets.Store, error)
	OpenBrowser func(context.Context, string) error
	Client      *http.Client
}

// Lifecycle is retained for one agent generation. Public control/status operations
// export no credentials; package-local admission is memory-only.
// Browser and agent must be on the same desktop. Remote/container callbacks,
// brokers, and forwarding are unsupported. Config is frozen until restart.
type Lifecycle struct {
	gate        workadmission.Gate
	ctx         context.Context
	cancel      context.CancelFunc
	manager     *Manager
	browser     func(context.Context, string) error
	setup       string
	unavailable bool
	closeOnce   sync.Once
}

type LifecycleStatus struct {
	State   string
	Action  string
	Account Status
}

func NewLifecycle(ctx context.Context, cfg config.GoogleWorkspaceConfig, options secrets.Options, d LifecycleDependencies) *Lifecycle {
	root, cancel := context.WithCancel(ctx)
	l := &Lifecycle{ctx: root, cancel: cancel, browser: d.OpenBrowser, setup: cfg.SetupIssue()}
	if l.setup != "" {
		return l
	}
	if root.Err() != nil {
		l.unavailable = true
		return l
	}
	if d.OpenStore == nil {
		l.unavailable = true
		return l
	}
	st, err := d.OpenStore(root, cfg.Connection, options)
	if err != nil || !secrets.IsCoordinated(st) {
		l.unavailable = true
		return l
	}
	l.manager, err = NewManager(st, cfg.Connection, Config{ClientID: cfg.ClientID, ClientSecret: cfg.ClientSecret, Scopes: cfg.Scopes, Client: d.Client, Options: options})
	if err != nil {
		l.unavailable = true
	}
	return l
}

func (l *Lifecycle) enter(parent context.Context) (context.Context, func(), error) {
	if !l.gate.Enter() {
		return nil, nil, ErrStopped
	}
	ctx, cancel := context.WithCancel(parent)
	stop := context.AfterFunc(l.ctx, cancel)
	done := func() { stop(); cancel(); l.gate.Leave() }
	if l.ctx.Err() != nil {
		done()
		return nil, nil, ErrStopped
	}
	if err := ctx.Err(); err != nil {
		done()
		return nil, nil, err
	}
	return ctx, done, nil
}

func (l *Lifecycle) Status(ctx context.Context) (LifecycleStatus, error) {
	_, done, err := l.enter(ctx)
	if err != nil {
		return LifecycleStatus{State: "stopped"}, err
	}
	defer done()
	if l.setup != "" {
		return LifecycleStatus{State: "setup-required", Action: l.setup}, nil
	}
	if l.unavailable {
		return LifecycleStatus{State: "storage-unavailable", Action: "Repair Google credential storage and restart the agent"}, nil
	}
	s, err := l.manager.Status()
	switch {
	case errors.Is(err, ErrIdentity), errors.Is(err, ErrLoginRequired):
		return LifecycleStatus{State: "reauthentication-required", Action: "Sign in again to validate your Google identity"}, nil
	case err != nil:
		return LifecycleStatus{State: "credential-unavailable", Action: "Check credential storage and approved scopes; reconnect Google"}, err
	case !s.Connected:
		return LifecycleStatus{State: "disconnected", Action: "Connect Google on this desktop"}, nil
	default:
		return LifecycleStatus{State: "connected", Account: s}, nil
	}
}
func (l *Lifecycle) Connect(ctx context.Context) error {
	return l.connect(ctx, loginAttemptTimeout)
}

// connect keeps the production attempt path testable without a five-minute wait.
func (l *Lifecycle) connect(ctx context.Context, timeout time.Duration) error {
	ctx, done, err := l.enter(ctx)
	if err != nil {
		return err
	}
	defer done()
	if l.setup != "" {
		return ErrSetupRequired
	}
	if l.unavailable {
		return ErrCredential
	}
	if l.browser == nil {
		return errors.New("Google Workspace browser opener unavailable")
	}
	return l.manager.login(ctx, l.browser, timeout)
}
func (l *Lifecycle) Disconnect(ctx context.Context) error {
	ctx, done, err := l.enter(ctx)
	if err != nil {
		return err
	}
	defer done()
	if l.setup != "" {
		return ErrSetupRequired
	}
	if l.unavailable {
		return ErrCredential
	}
	return l.manager.Disconnect(ctx)
}

// admitAccess participates in generation cancellation and draining without adding
// a token-bearing control/status/RPC surface. Future owned transport wiring must
// acquire a fresh snapshot per attempt, not cache it across requests.
func (l *Lifecycle) admitAccess(ctx context.Context) (AccessSnapshot, error) {
	ctx, done, err := l.enter(ctx)
	if err != nil {
		return AccessSnapshot{}, err
	}
	defer done()
	if l.setup != "" {
		return AccessSnapshot{}, ErrSetupRequired
	}
	if l.unavailable {
		return AccessSnapshot{}, ErrCredential
	}
	access, err := l.manager.AdmitAccess(ctx)
	// AfterFunc cancellation propagation is asynchronous. Check the generation
	// directly as well, so fencing cannot publish a late admission result.
	if stopped := l.ctx.Err(); stopped != nil {
		return AccessSnapshot{}, stopped
	}
	if err := ctx.Err(); err != nil {
		return AccessSnapshot{}, err
	}
	return access, err
}

// Fence is nonblocking: close admission and cancel HTTP/callback work before
// dependencies are drained. Shutdown never disconnects/revokes the account.
func (l *Lifecycle) Fence() { l.gate.Fence(); l.cancel() }
func (l *Lifecycle) Close() { l.closeOnce.Do(func() { l.Fence(); l.gate.Wait() }) }
