package main

import (
	"errors"
	"io"
	"net"
	"testing"
	"time"
)

// No TLS: demonstrates the preface -> held peer -> explicit close ordering.
func TestCloseBarrier(t *testing.T) {
	for _, mode := range []string{"release-close", "invalid", "eof", "timeout"} {
		t.Run(mode, func(t *testing.T) {
			peer, client := net.Pipe()
			defer peer.Close()
			defer client.Close()
			client.SetDeadline(time.Now().Add(time.Second))
			commands := make(chan string, 1)
			deadline := make(chan time.Time, 1)
			observed := make(chan struct{})
			done := make(chan error, 1)
			go func() {
				b := make([]byte, 24)
				if _, err := io.ReadFull(peer, b); err != nil {
					done <- err
					return
				}
				close(observed)
				done <- closeBarrier(peer, peer, commands, deadline)
			}()
			if _, err := client.Write([]byte("PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n")); err != nil {
				t.Fatal(err)
			}
			<-observed
			select {
			case <-done:
				t.Fatal("closed before release")
			default:
			}
			client.SetReadDeadline(time.Now().Add(10 * time.Millisecond))
			if _, err := client.Read(make([]byte, 1)); err == nil {
				t.Fatal("unexpected data")
			} else if ne, ok := err.(net.Error); !ok || !ne.Timeout() {
				t.Fatalf("peer not held: %v", err)
			}
			client.SetReadDeadline(time.Now().Add(time.Second))
			switch mode {
			case "eof":
				close(commands)
			case "timeout":
				deadline <- time.Now() // independent of blocked controller
			default:
				commands <- mode
			}
			select {
			case err := <-done:
				if (err == nil) != (mode == "release-close") {
					t.Fatalf("unexpected outcome: %v", err)
				}
			case <-time.After(time.Second):
				t.Fatal("cleanup stalled")
			}
			if _, err := client.Read(make([]byte, 1)); err != io.EOF {
				t.Fatalf("not closed: %v", err)
			}
		})
	}
}

// Failed control uses raw abort, not a potentially blocking TLS close-notify.
type testCloser struct {
	calls int
	err   error
}

func (c *testCloser) Close() error { c.calls++; return c.err }
func TestCloseBarrierCleanup(t *testing.T) {
	commands := make(chan string, 1)
	deadline := make(chan time.Time, 1)
	commands <- "release-close"
	deadline <- time.Now() // even a queued release cannot rescue an expired barrier
	graceful, raw := &testCloser{}, &testCloser{}
	if closeBarrier(graceful, raw, commands, deadline) == nil || graceful.calls != 0 || raw.calls != 1 {
		t.Fatal("expired release used graceful close or passed")
	}
	commands = make(chan string, 1)
	commands <- "release-close"
	graceful.err = errors.New("synthetic close failure")
	if closeBarrier(graceful, raw, commands, make(chan time.Time)) == nil || graceful.calls != 1 {
		t.Fatal("close failure passed")
	}
}
