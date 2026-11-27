package local

import (
	"context"
	"github.com/Microsoft/go-winio"
	"net"
)

// Test only: this does not establish approved production pipe protection.
func Listen(endpoint string) (net.Listener, error) { return winio.ListenPipe(endpoint, nil) }
func Dial(ctx context.Context, endpoint string) (net.Conn, error) {
	return winio.DialPipeContext(ctx, endpoint)
}
