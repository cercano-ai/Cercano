package local

import (
	"context"
	"net"
)

func Listen(endpoint string) (net.Listener, error) { return net.Listen("unix", endpoint) }
func Dial(ctx context.Context, endpoint string) (net.Conn, error) {
	return (&net.Dialer{}).DialContext(ctx, "unix", endpoint)
}
