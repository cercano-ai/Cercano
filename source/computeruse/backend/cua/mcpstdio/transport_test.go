package mcpstdio

import (
	"bufio"
	"bytes"
	"context"
	"github.com/modelcontextprotocol/go-sdk/mcp"
	"io"
	"testing"
	"time"
)

func TestAggregateIncludesUnsolicitedAndWhitespace(t *testing.T) {
	// Valid unsolicited messages and whitespace all spend the same budget;
	// decoding each notification successfully must not reset it.
	line := []byte("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/tools/list_changed\"}\n")
	payload := append(append(append([]byte{}, line...), []byte(" \t\n")...), line...)
	stopped := false
	c := &framedConn{r: bufio.NewReader(bytes.NewReader(payload)), frame: 128, remaining: len(payload) - 1, stop: func() { stopped = true }}
	c.readLimit.Store(128)
	if _, err := c.Read(context.Background()); err != nil {
		t.Fatal("first notification")
	}
	if _, err := c.Read(context.Background()); err != ErrExchange || !stopped {
		t.Fatal("aggregate budget")
	}
}
func TestCompleteFrameBeforeRelease(t *testing.T) {
	r, w := io.Pipe()
	defer r.Close()
	defer w.Close()
	c := &framedConn{r: bufio.NewReader(r), frame: 128, remaining: 256, stop: func() { r.Close(); w.Close() }}
	c.readLimit.Store(128)
	done := make(chan error, 1)
	go func() { _, err := c.Read(context.Background()); done <- err }()
	// A complete JSON value without its physical newline must not reach SDK.
	if _, err := w.Write([]byte(`{"jsonrpc":"2.0","method":"notifications/tools/list_changed"}`)); err != nil {
		t.Fatal(err)
	}
	select {
	case <-done:
		t.Fatal("released unterminated line")
	case <-time.After(20 * time.Millisecond):
	}
	w.Close()
	select {
	case err := <-done:
		if err != ErrExchange {
			t.Fatal("unterminated accepted")
		}
	case <-time.After(time.Second):
		t.Fatal("read blocked")
	}
}
func TestCloseBoundWithTrustedDelayedReaper(t *testing.T) {
	f, _ := fake(t, func(context.Context, *mcp.CallToolRequest) (*mcp.CallToolResult, error) { return nil, nil })
	release := make(chan struct{})
	defer close(release)
	wrapped := func(ctx context.Context) (*Child, error) {
		c, err := f(ctx)
		if err != nil {
			return nil, err
		}
		wait := c.Wait
		c.Wait = func() error { wait(); <-release; return nil }
		return c, nil
	}
	l := limits()
	l.CloseTimeout = 20 * time.Millisecond
	e, err := New(context.Background(), l, wrapped)
	if err != nil {
		t.Fatal(err)
	}
	start := time.Now()
	if e.Close() != ErrExchange || time.Since(start) > time.Second {
		t.Fatal("close unbounded")
	}
}
