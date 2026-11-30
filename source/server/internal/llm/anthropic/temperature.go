package anthropic

import (
	"sync"

	"cercano/source/server/internal/llm"
	"cercano/source/server/internal/modelevidence"
	"cercano/source/server/internal/modelmetadata"
)

// temperatureRejected reports whether an explicit temperature must be withheld
// from a request to model. Two sources answer: the shipped model evidence,
// which declares the models Anthropic documents as rejecting it, and this
// client's memory of a model that already rejected it.
//
// The decision is made here, at send time, and not where the request is built.
// Failover can deliver a request built for another provider's model to this
// adapter, so only the adapter knows the model that is really addressed.
func (c *Client) temperatureRejected(model string) bool {
	if c.tempDeprecated.Load(model) {
		return true
	}
	id := modelmetadata.Identity{Provider: c.Name(), BaseURL: c.cfg.BaseURL, Model: model}
	return modelevidence.ShippedTemperature(id) == modelmetadata.TemperatureUnsupported
}

// temperatureRetryReader gives a stream the recovery that Chat has. The SDK is
// lazy, so a rejected temperature surfaces on the first read and not at
// StreamChat. On that rejection the reader opens one replacement stream
// without the temperature. Nothing has reached the caller at that point, so
// the swap is invisible to it.
//
// Each physical stream carries its own usage attempt; this wrapper sits
// outside both.
type temperatureRetryReader struct {
	mu     sync.Mutex
	inner  llm.StreamReader
	closed bool
	// reopen opens the replacement stream. Nil once the first read is decided.
	// Only Next touches it, and a stream has one consumer.
	reopen func() llm.StreamReader
}

func (r *temperatureRetryReader) current() llm.StreamReader {
	r.mu.Lock()
	defer r.mu.Unlock()
	return r.inner
}

func (r *temperatureRetryReader) Next() (llm.StreamEvent, bool, error) {
	inner := r.current()
	ev, ok, err := inner.Next()
	reopen := r.reopen
	if reopen == nil {
		return ev, ok, err
	}
	r.reopen = nil
	if err == nil || !isTemperatureDeprecated(err) {
		return ev, ok, err
	}
	_ = inner.Close()
	next := reopen()
	r.mu.Lock()
	if r.closed {
		r.mu.Unlock()
		_ = next.Close()
		return ev, ok, err
	}
	r.inner = next
	r.mu.Unlock()
	return next.Next()
}

func (r *temperatureRetryReader) Close() error {
	r.mu.Lock()
	r.closed = true
	inner := r.inner
	r.mu.Unlock()
	return inner.Close()
}
