package main

import (
	"context"
	"fmt"
	"log"
	"os"
	"strings"
	"sync"

	"cercano/source/server/internal/crashlog"
	"cercano/source/server/internal/localruntime"
	"cercano/source/server/pkg/config"
)

// productionRuntimeDependencies is invocation-local ordinary startup policy.
// Defaults retain the complete existing manager (all providers, callbacks,
// orphan handling and download resumption), not a reduced test implementation.
// Prepared hosts deliberately do not use this legacy fallback policy: they keep
// their explicit authority connector and exact lifecycle-owned store.
type productionRuntimeDependencies struct {
	generation func(context.Context, config.Config, string, string) (localruntime.Manager, func() error, error)
	probe      func(string) error
	mode       func() string
	remote     func(context.Context) (productionRuntimeRemote, error)
	local      func(config.Config, *crashlog.Writer) localruntime.Manager
	warm       func(localruntime.Manager, config.Config)
}

type productionRuntimeRemote interface {
	localruntime.Manager
	Close() error
}

// Creating defaults performs no I/O; activation is checked before using them.
func productionRuntimeDefaults() productionRuntimeDependencies {
	return productionRuntimeDependencies{
		probe:      checkOllama,
		mode:       func() string { return os.Getenv(modelHostEnv) },
		remote:     func(ctx context.Context) (productionRuntimeRemote, error) { return newModelHostRemote(ctx) },
		local:      buildRuntimeManager,
		warm:       warmActiveRuntime,
	}
}

func (d productionRuntimeDependencies) validate() error {
	if d.probe == nil || d.mode == nil || d.remote == nil || d.local == nil || d.warm == nil {
		return fmt.Errorf("complete production runtime dependencies required")
	}
	return nil
}

// replaceStaleBuild returns a copy whose remote connector may replace a live
// model host that speaks the current API but was built from older code. Only
// a development generation host sets this: it manages the ambient host
// through the ordinary connector. Installed agents keep the adopt-only
// connector, and restart-after-upgrade keeps owning replacements. The
// in-process mode and local fallback are untouched.
func (d productionRuntimeDependencies) replaceStaleBuild() productionRuntimeDependencies {
	d.remote = func(ctx context.Context) (productionRuntimeRemote, error) { return newModelHostRemoteOpts(ctx, true) }
	return d
}

// connect preserves ordinary fallback and warming order. Cleanup closes the
// invocation-owned local manager or releases its remote attachment after
// Server.Shutdown; it never stops shared resources. Once guards duplicate
// cleanup within this invocation, not siblings.
func (d productionRuntimeDependencies) connect(ctx context.Context, cfg config.Config, events *crashlog.Writer) (localruntime.Manager, func() error, error) {
	if err := d.validate(); err != nil {
		return nil, nil, err
	}
	if strings.EqualFold(strings.TrimSpace(d.mode()), "inprocess") {
		return ownedProductionRuntime(d.local(cfg, events))
	}
	remote, err := d.remote(ctx)
	if err != nil {
		if ctxErr := ctx.Err(); ctxErr != nil {
			return nil, nil, fmt.Errorf("connecting to model host: %w", ctxErr)
		}
		log.Printf("[WARN] shared model host unavailable (%v); hosting local models in this process", err)
		events.LogRuntimeEvent(crashlog.EventModelHostUnavailable, err.Error(), crashlog.RuntimeInfo{}, map[string]any{"fallback": "inprocess"})
		return ownedProductionRuntime(d.local(cfg, events))
	}
	if remote == nil {
		return nil, nil, fmt.Errorf("runtime connector returned nil manager")
	}
	remote.SetEndpoints(localruntime.EndpointsFromConfig(cfg, openChatModel(cfg), openEmbeddingModel(cfg)))
	d.warm(remote, cfg)
	var once sync.Once
	var closeErr error
	return remote, func() error { once.Do(func() { closeErr = remote.Close() }); return closeErr }, nil
}

// Local factories transfer ownership; remote cleanup remains attachment-only.
func ownedProductionRuntime(manager localruntime.Manager) (localruntime.Manager, func() error, error) {
	if manager == nil {
		return nil, nil, fmt.Errorf("local runtime factory returned nil manager")
	}
	closer, ok := manager.(interface{ Close() error })
	if !ok {
		return nil, nil, fmt.Errorf("owned local runtime requires Close")
	}
	var once sync.Once
	var closeErr error
	return manager, func() error { once.Do(func() { closeErr = closer.Close() }); return closeErr }, nil
}
