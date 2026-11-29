package mcpstdio

import (
	"bufio"
	"context"
	"encoding/json"
	"errors"
	"io"
	"log/slog"
	"sync"
	"sync/atomic"
	"time"

	"github.com/modelcontextprotocol/go-sdk/mcp"
)

var ErrExchange = errors.New("mcpstdio: exchange failed")
var ErrConfig = errors.New("mcpstdio: invalid configuration")

// Limits must all be explicit and positive. SessionBytes counts every stdout
// byte, including initialization, unsolicited messages and blank lines.
// FrameBytes includes the terminating newline. ResponseBytes bounds serialized
// CallToolResult output; SDK decoding allocations are bounded by FrameBytes.
type Limits struct {
	FrameBytes, SessionBytes, ResponseBytes int
	InitTimeout, CallTimeout, CloseTimeout  time.Duration
}

// Child is an exclusively owned child. Trusted factories must promptly honor
// context, discard stderr, and return interruptible pipes. Terminate must be
// nonblocking and kill the owned process group, not merely its group leader.
// Exactly one goroutine calls Wait. No factory may return a shared process.
type Child struct {
	Stdout    io.ReadCloser
	Stdin     io.WriteCloser
	Terminate func() error
	Wait      func() error
}
type Factory func(context.Context) (*Child, error)

type Exchange struct {
	limits        Limits
	child         *Child
	session       *mcp.ClientSession
	conn          *framedConn
	once          sync.Once
	cleanupFailed atomic.Bool
	done          chan struct{}
	stopped       chan struct{}
	calls         chan struct{}
}

func New(ctx context.Context, limits Limits, factory Factory) (*Exchange, error) {
	if ctx == nil || factory == nil || limits.FrameBytes <= 0 || limits.SessionBytes < limits.FrameBytes || limits.ResponseBytes <= 0 || limits.InitTimeout <= 0 || limits.CallTimeout <= 0 || limits.CloseTimeout <= 0 {
		return nil, ErrConfig
	}
	initCtx, cancel := context.WithTimeout(ctx, limits.InitTimeout)
	defer cancel()
	child, err := factory(initCtx)
	if err != nil {
		return nil, ErrExchange
	}
	if child == nil || child.Stdout == nil || child.Stdin == nil || child.Terminate == nil || child.Wait == nil {
		return nil, ErrConfig
	}
	e := &Exchange{limits: limits, child: child, done: make(chan struct{}), stopped: make(chan struct{}), calls: make(chan struct{}, 1)}

	out, _ := (&mcp.IOTransport{Reader: io.NopCloser(&emptyReader{}), Writer: child.Stdin}).Connect(initCtx)
	conn := &framedConn{r: bufio.NewReaderSize(io.LimitReader(child.Stdout, int64(limits.SessionBytes)), min(limits.FrameBytes, 4096)), out: out, frame: limits.FrameBytes, remaining: limits.SessionBytes, stop: e.stop}
	conn.readLimit.Store(int64(limits.FrameBytes))
	e.conn = conn
	// Publish the outgoing connection before any cleanup owner can run.
	go func() {
		if child.Wait() != nil {
			e.cleanupFailed.Store(true)
		}
		e.stop()
		close(e.done)
	}()
	client := mcp.NewClient(&mcp.Implementation{Name: "cua-observation", Version: "1"}, &mcp.ClientOptions{Logger: slog.New(slog.NewTextHandler(io.Discard, nil)), Capabilities: &mcp.ClientCapabilities{}})
	finished := make(chan struct{})
	var session *mcp.ClientSession
	var connectErr error
	go func() { session, connectErr = client.Connect(initCtx, transport{conn}, nil); close(finished) }()
	select {
	case <-finished:
		if connectErr != nil || initCtx.Err() != nil {
			e.Close()
			return nil, ErrExchange
		}
		e.session = session
		return e, nil
	case <-initCtx.Done():
		e.Close()
		return nil, ErrExchange
	}
}

type emptyReader struct{}

func (*emptyReader) Read([]byte) (int, error) { return 0, io.EOF }
func (e *Exchange) stop() {
	e.once.Do(func() {
		close(e.stopped)
		// IOTransport.Close signals its otherwise unread EOF-delivery goroutine.
		// Close pipes first to interrupt writes; SDK Close does not join readers.
		_ = e.child.Stdin.Close()
		_ = e.child.Stdout.Close()
		_ = e.conn.out.Close()
		if e.child.Terminate() != nil {
			e.cleanupFailed.Store(true)
		}
	})
}

// Close is idempotent; it never waits longer than CloseTimeout. A timeout is
// reported statically, while the sole reaper remains responsible for Wait.
func (e *Exchange) Close() error {
	e.stop()
	timer := time.NewTimer(e.limits.CloseTimeout)
	defer timer.Stop()
	select {
	case <-e.done:
		if e.cleanupFailed.Load() {
			return ErrExchange
		}
		return nil
	case <-timer.C:
		return ErrExchange
	}
}

// CallTool never retries. Any failed/cancelled call ends this session. Only
// get_window_state is permitted. The complete SDK result is serialized, not
// just its first content block. Returned bytes belong exclusively to caller.
func (e *Exchange) CallTool(ctx context.Context, name string, argsJSON []byte, maxResponseBytes int) ([]byte, error) {
	if ctx == nil || name != "get_window_state" || maxResponseBytes <= 0 || len(argsJSON) > e.limits.FrameBytes || !json.Valid(argsJSON) {
		return nil, ErrConfig
	}
	callCtx, cancel := context.WithTimeout(ctx, e.limits.CallTimeout)
	defer cancel()
	select {
	case e.calls <- struct{}{}:
		defer func() { <-e.calls }()
	case <-callCtx.Done():
		e.Close()
		return nil, ErrExchange
	case <-e.stopped:
		return nil, ErrExchange
	}
	select {
	case <-e.stopped:
		return nil, ErrExchange
	default:
	}
	// Conservatively include the RPC envelope/newline in the caller's read
	// limit. The separate serialization check also catches JSON expansion.
	e.conn.readLimit.Store(int64(min(e.limits.FrameBytes, e.limits.ResponseBytes, maxResponseBytes)))
	defer e.conn.readLimit.Store(int64(e.limits.FrameBytes))
	args := append(json.RawMessage(nil), argsJSON...)
	type outcome struct {
		data []byte
		err  error
	}
	finished := make(chan outcome)
	go func() {
		defer clear(args)
		result, err := e.session.CallTool(callCtx, &mcp.CallToolParams{Name: "get_window_state", Arguments: args})
		var data []byte
		if err == nil {
			data, err = json.Marshal(result)
		}
		if len(data) > min(maxResponseBytes, e.limits.ResponseBytes) {
			err = ErrExchange
		}
		if err != nil {
			clear(data)
			data = nil
		}
		select {
		case finished <- outcome{data, err}:
		case <-callCtx.Done():
			clear(data)
		}
	}()
	select {
	case r := <-finished:
		if r.err != nil || callCtx.Err() != nil {
			clear(r.data)
			e.Close()
			return nil, ErrExchange
		}
		return r.data, nil
	case <-callCtx.Done():
		e.Close()
		return nil, ErrExchange
	case <-e.stopped:
		cancel()
		e.Close()
		return nil, ErrExchange
	}
}
