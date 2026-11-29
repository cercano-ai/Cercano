package mcpstdio

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"io"
	"runtime"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"github.com/modelcontextprotocol/go-sdk/mcp"
)

func limits() Limits { return Limits{4096, 16384, 4096, time.Second, time.Second, time.Second} }
func fake(t *testing.T, handler func(context.Context, *mcp.CallToolRequest) (*mcp.CallToolResult, error)) (Factory, *atomic.Int32) {
	t.Helper()
	waits := new(atomic.Int32)
	return func(context.Context) (*Child, error) {
		fromClient, toServer := io.Pipe()
		fromServer, toClient := io.Pipe()
		done := make(chan struct{})
		var once sync.Once
		stop := func() {
			once.Do(func() { fromClient.Close(); toServer.Close(); fromServer.Close(); toClient.Close(); close(done) })
		}
		server := mcp.NewServer(&mcp.Implementation{Name: "fake", Version: "1"}, nil)
		server.AddTool(&mcp.Tool{Name: "get_window_state", InputSchema: map[string]any{"type": "object"}}, handler)
		_, err := server.Connect(context.Background(), &mcp.IOTransport{Reader: fromClient, Writer: toClient}, nil)
		if err != nil {
			t.Fatal("fake connect failed")
		}
		t.Cleanup(stop)
		return &Child{Stdout: fromServer, Stdin: toServer, Terminate: func() error { stop(); return nil }, Wait: func() error { waits.Add(1); <-done; return nil }}, nil
	}, waits
}
func TestResult(t *testing.T) {
	factory, waits := fake(t, func(context.Context, *mcp.CallToolRequest) (*mcp.CallToolResult, error) {
		return &mcp.CallToolResult{Content: []mcp.Content{&mcp.TextContent{Text: "one"}, &mcp.TextContent{Text: "two"}}, StructuredContent: map[string]any{"x": "value"}, IsError: true}, nil
	})
	e, err := New(context.Background(), limits(), factory)
	if err != nil {
		t.Fatal(err)
	}
	got, err := e.CallTool(context.Background(), "get_window_state", []byte(`{}`), 4096)
	if err != nil {
		t.Fatal(err)
	}
	var value map[string]any
	if json.Unmarshal(got, &value) != nil || value["isError"] != true || len(value["content"].([]any)) != 2 || value["structuredContent"].(map[string]any)["x"] != "value" {
		t.Fatal("result fidelity")
	}
	if e.Close() != nil || e.Close() != nil || waits.Load() != 1 {
		t.Fatal("cleanup")
	}
}
func TestResponseLimit(t *testing.T) {
	f, _ := fake(t, func(context.Context, *mcp.CallToolRequest) (*mcp.CallToolResult, error) {
		return &mcp.CallToolResult{Content: []mcp.Content{&mcp.TextContent{Text: "long result"}}}, nil
	})
	e, err := New(context.Background(), limits(), f)
	if err != nil {
		t.Fatal(err)
	}
	defer e.Close()
	if data, err := e.CallTool(context.Background(), "get_window_state", []byte(`{}`), 2); err == nil || len(data) != 0 {
		t.Fatal("response bound")
	}
}
func TestBlockedCall(t *testing.T) {
	f, _ := fake(t, func(ctx context.Context, _ *mcp.CallToolRequest) (*mcp.CallToolResult, error) {
		<-ctx.Done()
		return nil, ctx.Err()
	})
	e, err := New(context.Background(), limits(), f)
	if err != nil {
		t.Fatal(err)
	}
	defer e.Close()
	ctx, cancel := context.WithTimeout(context.Background(), 20*time.Millisecond)
	defer cancel()
	if _, err = e.CallTool(ctx, "get_window_state", []byte(`{}`), 4096); err == nil {
		t.Fatal("cancel")
	}
}
func rawFactory(payload []byte, block bool) Factory {
	return func(context.Context) (*Child, error) {
		r, w := io.Pipe()
		in, out := io.Pipe()
		done := make(chan struct{})
		var once sync.Once
		stop := func() { once.Do(func() { r.Close(); w.Close(); in.Close(); out.Close(); close(done) }) }
		go func() { io.Copy(io.Discard, in) }()
		go func() {
			w.Write(payload)
			if !block {
				w.Close()
			}
		}()
		return &Child{Stdout: r, Stdin: out, Terminate: func() error { stop(); return nil }, Wait: func() error { <-done; return nil }}, nil
	}
}
func TestBadInitialization(t *testing.T) {
	for name, payload := range map[string][]byte{"oversize": bytes.Repeat([]byte("x"), 5000), "unterminated": []byte(`{}`), "multiline": []byte("{\n}\n"), "malformed": []byte("not json\n"), "whitespace": bytes.Repeat([]byte(" \n"), 9000), "exit": nil, "two-values": []byte("{} {}\n")} {
		t.Run(name, func(t *testing.T) {
			l := limits()
			l.InitTimeout = 50 * time.Millisecond
			if e, err := New(context.Background(), l, rawFactory(payload, false)); err == nil {
				e.Close()
				t.Fatal("accepted bad initialization")
			}
		})
	}
	t.Run("blocked", func(t *testing.T) {
		l := limits()
		l.InitTimeout = 20 * time.Millisecond
		if _, err := New(context.Background(), l, rawFactory(nil, true)); err == nil {
			t.Fatal("init timeout")
		}
	})
}
func TestAllowlist(t *testing.T) {
	f, _ := fake(t, func(context.Context, *mcp.CallToolRequest) (*mcp.CallToolResult, error) {
		t.Error("unexpected call")
		return nil, ErrExchange
	})
	e, err := New(context.Background(), limits(), f)
	if err != nil {
		t.Fatal(err)
	}
	defer e.Close()
	if _, err = e.CallTool(context.Background(), "click", []byte(`{}`), 4096); err != ErrConfig {
		t.Fatal("allowlist")
	}
}

func sdkReaders() int {
	b := make([]byte, 1<<20)
	n := runtime.Stack(b, true)
	return strings.Count(string(b[:n]), "mcp.newIOConn.func1")
}
func TestOutgoingLifecycle(t *testing.T) {
	before := sdkReaders()
	for i := 0; i < 10; i++ {
		f, _ := fake(t, func(context.Context, *mcp.CallToolRequest) (*mcp.CallToolResult, error) { return nil, nil })
		e, err := New(context.Background(), limits(), f)
		if err != nil {
			t.Fatal(err)
		}
		if err := e.Close(); err != nil {
			t.Fatal(err)
		}
	}
	deadline := time.Now().Add(time.Second)
	for sdkReaders() > before && time.Now().Before(deadline) {
		time.Sleep(time.Millisecond)
	}
	if after := sdkReaders(); after > before {
		t.Fatalf("SDK reader goroutines %d -> %d", before, after)
	}
}
func TestWaitFailure(t *testing.T) {
	f, _ := fake(t, func(context.Context, *mcp.CallToolRequest) (*mcp.CallToolResult, error) { return nil, nil })
	wrapped := func(ctx context.Context) (*Child, error) {
		c, err := f(ctx)
		wait := c.Wait
		c.Wait = func() error { _ = wait(); return errors.New("private wait failure") }
		return c, err
	}
	e, err := New(context.Background(), limits(), wrapped)
	if err != nil {
		t.Fatal(err)
	}
	if err := e.Close(); err != ErrExchange {
		t.Fatalf("Close = %v; want static cleanup failure", err)
	}
}

func TestFailedInitLifecycle(t *testing.T) {
	before := sdkReaders()
	for _, early := range []bool{false, true} {
		for i := 0; i < 10; i++ {
			f := rawFactory([]byte("bad\n"), false)
			if early {
				f = func(context.Context) (*Child, error) {
					return &Child{Stdout: io.NopCloser(strings.NewReader("")), Stdin: discardWriter{}, Terminate: func() error { return nil }, Wait: func() error { return nil }}, nil
				}
			}
			if e, err := New(context.Background(), limits(), f); err == nil {
				e.Close()
				t.Fatal("unexpected initialization")
			}
		}
	}
	deadline := time.Now().Add(time.Second)
	for sdkReaders() > before && time.Now().Before(deadline) {
		time.Sleep(time.Millisecond)
	}
	if after := sdkReaders(); after > before {
		t.Fatalf("failed-init SDK readers %d -> %d", before, after)
	}
}
func TestTerminateFailureConcurrentClose(t *testing.T) {
	f, _ := fake(t, func(context.Context, *mcp.CallToolRequest) (*mcp.CallToolResult, error) { return nil, nil })
	e, err := New(context.Background(), limits(), func(ctx context.Context) (*Child, error) {
		c, err := f(ctx)
		stop := c.Terminate
		c.Terminate = func() error { _ = stop(); return errors.New("private kill failure") }
		return c, err
	})
	if err != nil {
		t.Fatal(err)
	}
	var wg sync.WaitGroup
	for i := 0; i < 10; i++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			if err := e.Close(); err != ErrExchange {
				t.Errorf("Close = %v", err)
			}
		}()
	}
	wg.Wait()
}
func TestDelayedWaitBound(t *testing.T) {
	f, waits := fake(t, func(context.Context, *mcp.CallToolRequest) (*mcp.CallToolResult, error) { return nil, nil })
	release := make(chan struct{})
	defer close(release)
	l := limits()
	l.CloseTimeout = 20 * time.Millisecond
	e, err := New(context.Background(), l, func(ctx context.Context) (*Child, error) {
		c, err := f(ctx)
		wait := c.Wait
		c.Wait = func() error { err := wait(); <-release; return err }
		return c, err
	})
	if err != nil {
		t.Fatal(err)
	}
	start := time.Now()
	if e.Close() != ErrExchange || time.Since(start) > time.Second {
		t.Fatal("unbounded close")
	}
	if waits.Load() != 1 {
		t.Fatal("Wait owner")
	}
}
