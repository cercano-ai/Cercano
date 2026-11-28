package agentclient

import (
	"context"
	"errors"
	"testing"
)

func TestGoogleSignInTopology(t *testing.T) {
	for _, tc := range []struct {
		name   string
		client *Client
		want   bool
	}{
		{"nil", nil, false},
		{"default localhost", &Client{addr: "localhost:8080"}, true},
		{"local IPv4", &Client{addr: "127.0.0.1:8080"}, true},
		{"local IPv6", &Client{addr: "[::1]:8080"}, true},
		{"remote IP", &Client{addr: "192.0.2.1:8080"}, false},
		{"remote hostname", &Client{addr: "remote.example:8080"}, false},
		{"malformed", &Client{addr: "localhost"}, false},
		{"explicit localhost", &Client{addr: "localhost:8080", connectOnly: true}, false},
		{"explicit loopback", &Client{addr: "127.0.0.1:8080", connectOnly: true}, false},
	} {
		t.Run(tc.name, func(t *testing.T) {
			if got := tc.client.GoogleSignInSupported(); got != tc.want {
				t.Fatalf("supported = %v, want %v", got, tc.want)
			}
			if !tc.want {
				// No RPC connection exists: refusal must precede any network call.
				_, err := tc.client.ConnectGoogle(context.Background())
				if !errors.Is(err, ErrGoogleTopology) {
					t.Fatalf("connect error = %v", err)
				}
			}
		})
	}
}
