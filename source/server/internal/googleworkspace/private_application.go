package googleworkspace

import (
	"context"
	"os"
	"path/filepath"
	"sync"
	"time"

	"cercano/source/server/internal/agenttools"
	mcphost "cercano/source/server/internal/mcp_host"
)

// PrivateToolRuntime is trusted static application bootstrap, never user YAML,
// RPC input or environment. Nil means setup-required. The release assembler must
// supply a packaged absolute executable and credential-free static launcher args,
// a private authority root, and the complete audited tool/scope policy. No source
// checkout discovery or default registration, policy or runtime is provided.
// Registry must be the application's permission-gated tool registry.
type PrivateToolRuntime struct {
	Root, Executable string
	Args             []string
	ToolScopes       map[string][]string
	Registry         *agenttools.Registry
}

// runtimeConfigured checks only trusted bootstrap; errors never expose paths.
func runtimeConfigured(r *PrivateToolRuntime) bool {
	if r == nil || r.Registry == nil || !filepath.IsAbs(r.Executable) || !filepath.IsAbs(r.Root) || len(r.ToolScopes) == 0 {
		return false
	}
	st, err := os.Stat(r.Executable)
	if err != nil || !st.Mode().IsRegular() || st.Mode().Perm()&0111 == 0 {
		return false
	}
	for id, scopes := range r.ToolScopes {
		if id == "" || len(scopes) == 0 {
			return false
		}
		for _, s := range scopes {
			if s == "" {
				return false
			}
		}
	}
	return true
}

type privateToolGeneration struct {
	ctx    context.Context
	cancel context.CancelFunc
	done   chan struct{}
	ready  bool
}

func (l *Lifecycle) stopTools(wait bool) {
	l.toolsMu.Lock()
	l.toolsEpoch++
	g := l.tools
	if g != nil {
		g.cancel()
		g.ready = false
	}
	l.toolsMu.Unlock()
	if wait && g != nil {
		<-g.done
	}
}

// StartPrivateTools is an explicit trusted composition operation, not an RPC or
// execution API. Account connection alone never implies tool readiness. Failed
// attempts are terminal; no automatic restart or tool mutation replay occurs.
func (l *Lifecycle) StartPrivateTools(parent context.Context) error {
	l.toolsMu.Lock()
	epoch := l.toolsEpoch
	l.toolsMu.Unlock()
	ctx, leave, err := l.enterControl(parent)
	if err != nil {
		return err
	}
	defer leave()
	l.toolsMu.Lock()
	// A reconnect/logout may cancel before this operation installs its generation.
	// Do not let a queued or not-yet-installed startup escape that fence.
	if epoch != l.toolsEpoch {
		l.toolsMu.Unlock()
		return context.Canceled
	}
	if l.tools != nil {
		select {
		case <-l.tools.done:
		default:
			l.toolsMu.Unlock()
			return ErrSetupRequired
		}
	}
	r := l.runtime
	if !runtimeConfigured(r) {
		l.toolsMu.Unlock()
		return ErrSetupRequired
	}
	gctx, cancel := context.WithCancel(l.ctx)
	g := &privateToolGeneration{ctx: gctx, cancel: cancel, done: make(chan struct{})}
	l.tools = g
	l.toolsMu.Unlock()
	stop := context.AfterFunc(ctx, cancel)
	var owner *mcphost.OwnedPrivateHTTP
	var catalog *mcphost.PrivateCatalog
	handed := false
	cleanup := func() {
		cancel()
		if owner != nil {
			_ = owner.Close()
		}
		if catalog != nil {
			_ = catalog.Close()
		}
		close(g.done)
	}
	defer func() {
		stop()
		if !handed {
			cleanup()
		}
	}()
	// Initial credential work must observe BOTH the operation deadline and
	// generation cancellation: reconnect/logout cancel the generation before
	// waiting for control serialization. Keep the caller's deadline metadata.
	admissionCtx, cancelAdmission := context.WithCancel(ctx)
	stopAdmission := context.AfterFunc(gctx, cancelAdmission)
	snapshot, err := l.admitAccess(admissionCtx)
	stopAdmission()
	cancelAdmission()
	if err != nil {
		return err
	}
	if err := gctx.Err(); err != nil {
		return err
	}
	if err := ctx.Err(); err != nil {
		return err
	}
	scopes := map[string]bool{}
	for _, s := range snapshot.Scopes() {
		scopes[s] = true
	}
	ids := []string{}
	for id, required := range r.ToolScopes {
		if id == "" || len(required) == 0 {
			return ErrSetupRequired
		}
		for _, s := range required {
			if s == "" || !scopes[s] {
				return ErrScopes
			}
		}
		ids = append(ids, id)
	}
	var mu sync.Mutex
	var binding *PrivateMetadataBinding
	owner, err = mcphost.StartOwnedPrivateHTTP(gctx, mcphost.OwnedPrivateConfig{Root: r.Root, Executable: r.Executable, Args: r.Args, Resolver: func(c context.Context, a mcphost.PrivateAttempt) (mcphost.PrivateAdmission, error) {
		fresh, e := l.admitAccess(c)
		if e != nil {
			cancel()
			return mcphost.PrivateAdmission{}, e
		}
		granted := map[string]bool{}
		for _, scope := range fresh.Scopes() {
			granted[scope] = true
		}
		for _, required := range r.ToolScopes {
			for _, scope := range required {
				if !granted[scope] {
					cancel()
					return mcphost.PrivateAdmission{}, ErrScopes
				}
			}
		}
		mu.Lock()
		defer mu.Unlock()
		if binding == nil {
			binding, e = NewPrivateMetadataBinding(l.connection, a.Generation, snapshot)
		}
		if e != nil || gctx.Err() != nil {
			cancel()
			return mcphost.PrivateAdmission{}, ErrStopped
		}
		admitted, e := binding.Encode(fresh, a, time.Now())
		if e != nil {
			cancel()
		}
		return admitted, e
	}})
	if err != nil {
		return ErrSetupRequired
	}
	// Serialize catalog publication against disconnect/fence readiness. Requests
	// remain canceled even if a cached tool handle survives catalog removal.
	if gctx.Err() == nil && l.ctx.Err() == nil {
		catalog, err = mcphost.AttachPrivateCatalog(gctx, owner, r.Registry, ids)
	} else {
		err = ErrStopped
	}
	l.toolsMu.Lock()
	if err == nil && gctx.Err() == nil && l.ctx.Err() == nil {
		g.ready = true
	} else {
		cancel()
		err = ErrSetupRequired
	}
	l.toolsMu.Unlock()
	if err != nil {
		return err
	}
	handed = true
	go func() {
		select {
		case <-gctx.Done():
		case <-owner.Done():
		}
		cleanup()
	}()
	return nil
}

func (l *Lifecycle) PrivateToolsState() string {
	l.toolsMu.Lock()
	defer l.toolsMu.Unlock()
	if !runtimeConfigured(l.runtime) {
		return "setup-required"
	}
	if l.tools != nil && l.tools.ready && l.tools.ctx.Err() == nil && l.ctx.Err() == nil {
		return "ready"
	}
	return "unavailable"
}
