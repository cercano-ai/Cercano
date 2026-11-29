package mcphost

import (
	"context"
	"net/http"
)

// OwnedPrivateHTTP is one non-restartable owned process generation. Close must
// be called (or the launch context canceled). Cancellation kills/reaps even a
// child that ignores owner EOF. Already admitted remote effects are not undone.
type OwnedPrivateHTTP struct {
	client *http.Client
	cancel context.CancelFunc
	done   chan struct{}
}

func (p *OwnedPrivateHTTP) Close() error { p.cancel(); <-p.done; return nil }

// Done closes after the owned child exits and is reaped.
func (p *OwnedPrivateHTTP) Done() <-chan struct{} { return p.done }
