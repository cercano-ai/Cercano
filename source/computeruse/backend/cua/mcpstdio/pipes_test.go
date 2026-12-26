package mcpstdio

import (
	"context"
	"errors"
	"io"
	"runtime"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"github.com/modelcontextprotocol/go-sdk/mcp"
)

func TestPipesExternalOwnership(t *testing.T) {
	f, waits := fake(t, func(context.Context, *mcp.CallToolRequest) (*mcp.CallToolResult, error) {
		return &mcp.CallToolResult{Content: []mcp.Content{&mcp.TextContent{Text: "synthetic"}}}, nil
	})
	child, _ := f(context.Background())
	e, err := NewPipes(context.Background(), limits(), child.Stdout, child.Stdin)
	if err != nil {
		t.Fatal(err)
	}
	if _, err := e.CallTool(context.Background(), "get_window_state", []byte(`{}`), 4096); err != nil {
		t.Fatal(err)
	}
	if e.Close() != nil || e.Close() != nil || waits.Load() != 0 {
		t.Fatal("external ownership")
	}
	// Only the external owner invokes lifecycle callbacks.
	child.Terminate()
	child.Wait()
	if waits.Load() != 1 {
		t.Fatal("reaper")
	}
}

func TestPipesFailedInitializationClosesStreams(t *testing.T) {
	r, w := io.Pipe()
	in, out := io.Pipe()
	defer w.Close()
	defer in.Close()
	go io.Copy(io.Discard, in)
	l := limits()
	l.InitTimeout = 20 * time.Millisecond
	if e, err := NewPipes(context.Background(), l, r, out); e != nil || err != ErrExchange {
		t.Fatal("initialization")
	}
	if _, err := w.Write([]byte("x")); err == nil {
		t.Fatal("reader open")
	}
	if _, err := out.Write([]byte("x")); err == nil {
		t.Fatal("writer open")
	}
}

func TestPipesResponseBound(t *testing.T) {
	f, _ := fake(t, func(context.Context, *mcp.CallToolRequest) (*mcp.CallToolResult, error) {
		return &mcp.CallToolResult{Content: []mcp.Content{&mcp.TextContent{Text: "synthetic"}}}, nil
	})
	child, _ := f(context.Background())
	e, err := NewPipes(context.Background(), limits(), child.Stdout, child.Stdin)
	if err != nil {
		t.Fatal(err)
	}
	defer e.Close()
	if data, err := e.CallTool(context.Background(), "get_window_state", []byte(`{}`), 2); err != ErrExchange || len(data) != 0 {
		t.Fatal("bound")
	}
}

// counted endpoints still really close their in-memory pipes on injected error.
type countedReader struct {
	io.ReadCloser
	closes   atomic.Int32
	closeErr error
}

func (r *countedReader) Close() error { r.closes.Add(1); _ = r.ReadCloser.Close(); return r.closeErr }

type countedWriter struct {
	io.WriteCloser
	closes   atomic.Int32
	closeErr error
}

func (w *countedWriter) Close() error { w.closes.Add(1); _ = w.WriteCloser.Close(); return w.closeErr }

func TestPipesInvalidConfigRetainsCallerOwnership(t *testing.T) {
	for _, name := range []string{"context", "limits", "reader", "writer"} {
		t.Run(name, func(t *testing.T) {
			r, peerW := io.Pipe()
			peerR, w := io.Pipe()
			defer r.Close()
			defer peerW.Close()
			defer peerR.Close()
			defer w.Close()
			cr, cw := &countedReader{ReadCloser: r}, &countedWriter{WriteCloser: w}
			var ctx context.Context = context.Background()
			l := limits()
			var reader io.ReadCloser = cr
			var writer io.WriteCloser = cw
			switch name {
			case "context":
				ctx = nil
			case "limits":
				l.CloseTimeout = 0
			case "reader":
				reader = nil
			case "writer":
				writer = nil
			}
			if e, err := NewPipes(ctx, l, reader, writer); e != nil || err != ErrConfig {
				t.Fatal("config")
			}
			if cr.closes.Load() != 0 || cw.closes.Load() != 0 {
				t.Fatal("took caller ownership")
			}
		})
	}
}

func TestPipesConcurrentCloseStaticSticky(t *testing.T) {
	for _, fault := range []string{"none", "reader", "writer", "both"} {
		t.Run(fault, func(t *testing.T) {
			f, waits := fake(t, func(context.Context, *mcp.CallToolRequest) (*mcp.CallToolResult, error) { return nil, nil })
			child, _ := f(context.Background())
			defer child.Terminate()
			r, w := &countedReader{ReadCloser: child.Stdout}, &countedWriter{WriteCloser: child.Stdin}
			if fault == "reader" || fault == "both" {
				r.closeErr = errors.New("private reader")
			}
			if fault == "writer" || fault == "both" {
				w.closeErr = errors.New("private writer")
			}
			e, err := NewPipes(context.Background(), limits(), r, w)
			if err != nil {
				t.Fatal(err)
			}
			var want error
			if fault != "none" {
				want = ErrExchange
			}
			var wg sync.WaitGroup
			for i := 0; i < 32; i++ {
				wg.Add(1)
				go func() {
					defer wg.Done()
					if err := e.Close(); err != want {
						t.Errorf("close = %v, want static %v", err, want)
					}
				}()
			}
			wg.Wait()
			if e.Close() != want || r.closes.Load() == 0 || w.closes.Load() == 0 || waits.Load() != 0 {
				t.Fatal("sticky stream-only close")
			}
		})
	}
}

func TestPipesRepeatedFailedInitializationDoesNotLeak(t *testing.T) {
	before, readers := runtime.NumGoroutine(), sdkReaders()
	for i := 0; i < 30; i++ {
		r, peerW := io.Pipe()
		peerR, w := io.Pipe()
		cr, cw := &countedReader{ReadCloser: r}, &countedWriter{WriteCloser: w}
		drained := make(chan struct{})
		go func() { defer close(drained); _, _ = io.Copy(io.Discard, peerR) }()
		l := limits()
		l.InitTimeout = 5 * time.Millisecond
		e, err := NewPipes(context.Background(), l, cr, cw)
		// Retain independent test cleanup even if the constructor regresses.
		_ = r.Close()
		_ = w.Close()
		_ = peerW.Close()
		_ = peerR.Close()
		select {
		case <-drained:
		case <-time.After(time.Second):
			t.Fatal("drain leaked")
		}
		if e != nil {
			_ = e.Close()
		}
		if e != nil || err != ErrExchange || cr.closes.Load() == 0 || cw.closes.Load() == 0 {
			t.Fatal("failed initialization ownership")
		}
	}
	deadline := time.Now().Add(time.Second)
	for (runtime.NumGoroutine() > before || sdkReaders() > readers) && time.Now().Before(deadline) {
		runtime.Gosched()
		time.Sleep(time.Millisecond)
	}
	if runtime.NumGoroutine() > before || sdkReaders() > readers {
		t.Fatal("failed initialization leaked goroutines")
	}
}
