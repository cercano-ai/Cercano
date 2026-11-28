package agentclient

import (
	"context"
	"errors"
	"io"
	"net"

	"cercano/source/server/pkg/proto"
)

var ErrGoogleTopology = errors.New("Google browser sign-in requires the local desktop agent; explicit remote addresses and forwarded/container connections are unsupported")

// GoogleSignInSupported is deliberately conservative: explicit existing-server
// selection is remote intent even if the address happens to be loopback.
func (c *Client) GoogleSignInSupported() bool {
	if c == nil || c.connectOnly {
		return false
	}
	host, _, err := net.SplitHostPort(c.addr)
	return err == nil && (host == "localhost" || (net.ParseIP(host) != nil && net.ParseIP(host).IsLoopback()))
}
func (c *Client) GoogleStatus(ctx context.Context) (*proto.GoogleAccountStatus, error) {
	return c.readAgent().GetGoogleStatus(ctx, &proto.GoogleAccountRequest{})
}
func (c *Client) DisconnectGoogle(ctx context.Context) (*proto.GoogleAccountStatus, error) {
	return c.readAgent().DisconnectGoogle(ctx, &proto.GoogleAccountRequest{})
}

type GoogleAccountMsg struct {
	Status *proto.GoogleAccountStatus
	Err    error
}

func (c *Client) ConnectGoogle(parent context.Context) (<-chan GoogleAccountMsg, error) {
	if !c.GoogleSignInSupported() {
		return nil, ErrGoogleTopology
	}
	ctx, cancel := context.WithCancel(parent)
	go func() {
		select {
		case <-c.stopWatch:
			cancel()
		case <-ctx.Done():
		}
	}()
	stream, err := c.readAgent().ConnectGoogle(ctx, &proto.GoogleAccountRequest{})
	if err != nil {
		cancel()
		return nil, err
	}
	out := make(chan GoogleAccountMsg, 1)
	go func() {
		defer cancel()
		defer close(out)
		for {
			st, err := stream.Recv()
			if errors.Is(err, io.EOF) {
				return
			}
			msg := GoogleAccountMsg{Status: st}
			if err != nil {
				msg.Err = errors.New("Google account connection unavailable")
			}
			select {
			case out <- msg:
			case <-ctx.Done():
				return
			}
			if err != nil || st.GetDone() {
				return
			}
		}
	}()
	return out, nil
}
