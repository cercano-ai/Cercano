// Package mcpstdio is a private, bounded stdio adapter for CUA observations.
package mcpstdio

import (
	"bufio"
	"bytes"
	"context"
	"io"
	"sync"
	"sync/atomic"

	"github.com/modelcontextprotocol/go-sdk/jsonrpc"
	"github.com/modelcontextprotocol/go-sdk/mcp"
)

type discardWriter struct{}

func (discardWriter) Write(p []byte) (int, error) { return len(p), nil }
func (discardWriter) Close() error                { return nil }

// framedConn uses the SDK decoder independently for each complete physical
// line. In particular the SDK cannot join a truncated JSON value to the next
// line, nor release the first of two values before rejecting the second.
type framedConn struct {
	r                *bufio.Reader
	out              mcp.Connection
	frame, remaining int
	readLimit        atomic.Int64
	stop             func()
	once             sync.Once
}

func (c *framedConn) SessionID() string { return "" }
func (c *framedConn) Close() error      { c.once.Do(c.stop); return nil }
func (c *framedConn) Write(ctx context.Context, m jsonrpc.Message) error {
	if err := c.out.Write(ctx, m); err != nil {
		c.Close()
		return ErrExchange
	}
	return nil
}
func (c *framedConn) Read(ctx context.Context) (jsonrpc.Message, error) {
	for {
		line := make([]byte, 0, min(c.frame, 4096))
		for {
			b, err := c.r.ReadByte()
			if err != nil {
				clear(line)
				c.Close()
				return nil, ErrExchange
			}
			c.remaining--
			if c.remaining < 0 || len(line) >= c.frame || int64(len(line)) >= c.readLimit.Load() {
				clear(line)
				c.Close()
				return nil, ErrExchange
			}
			line = append(line, b)
			if b == '\n' {
				break
			}
		}
		if len(bytes.TrimSpace(line)) == 0 {
			clear(line)
			continue
		}
		decoder, _ := (&mcp.IOTransport{Reader: io.NopCloser(bytes.NewReader(line)), Writer: discardWriter{}}).Connect(ctx)
		msg, err := decoder.Read(ctx)
		if err == nil {
			_, end := decoder.Read(ctx)
			if end != io.EOF {
				err = ErrExchange
			}
		}
		decoder.Close()
		clear(line)
		if err != nil {
			c.Close()
			return nil, ErrExchange
		}
		return msg, nil
	}
}

type transport struct{ conn *framedConn }

func (t transport) Connect(context.Context) (mcp.Connection, error) { return t.conn, nil }
