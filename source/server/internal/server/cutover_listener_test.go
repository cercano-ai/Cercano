package server

import (
	"fmt"
	"net"
	"strconv"
	"strings"
	"testing"
)

const (
	fixtureDeniedPortsEnv = "CERCANO_TEST_DENIED_LOOPBACK_PORTS"
	cutoverListenAttempts = 32
)

// listenCutoverFixture keeps the accepted listener bound for gRPC. The runner's
// outbound policy can deny a port even when binding a TCP listener succeeds.
func listenCutoverFixture(deniedCSV string, listen func() (net.Listener, error)) (net.Listener, error) {
	if deniedCSV == "" {
		return listen()
	}
	denied := make(map[int]bool)
	for _, field := range strings.Split(deniedCSV, ",") {
		port, err := strconv.ParseUint(field, 10, 16)
		if err != nil || port == 0 {
			return nil, fmt.Errorf("%s: invalid port %q", fixtureDeniedPortsEnv, field)
		}
		denied[int(port)] = true
	}
	for range cutoverListenAttempts {
		listener, err := listen()
		if err != nil {
			return nil, fmt.Errorf("bind cutover fixture loopback listener: %w", err)
		}
		addr := listener.Addr().(*net.TCPAddr) // listen binds TCP only
		if !denied[addr.Port] {
			return listener, nil
		}
		if err := listener.Close(); err != nil {
			return nil, fmt.Errorf("close denied cutover fixture listener on %s: %w", addr, err)
		}
	}
	return nil, fmt.Errorf("cutover fixture: all %d loopback listener allocations matched %s", cutoverListenAttempts, fixtureDeniedPortsEnv)
}

// Stub just the operations used by the allocator so neither the kernel's port
// choice nor the host's current listeners affect the regression.
type cutoverListenerStub struct {
	net.Listener
	port   int
	closed bool
}

func (l *cutoverListenerStub) Addr() net.Addr {
	return &net.TCPAddr{IP: net.IPv4(127, 0, 0, 1), Port: l.port}
}
func (l *cutoverListenerStub) Close() error { l.closed = true; return nil }

func TestCutoverFixtureListener(t *testing.T) {
	t.Run("reject_then_keep", func(t *testing.T) {
		first := &cutoverListenerStub{port: 52788}
		second := &cutoverListenerStub{port: 52940}
		allowed := &cutoverListenerStub{port: 52941}
		candidates := []*cutoverListenerStub{first, second, allowed}
		calls := 0
		got, err := listenCutoverFixture("52788,52940", func() (net.Listener, error) {
			if calls >= len(candidates) || (calls > 0 && !candidates[calls-1].closed) {
				t.Fatal("unexpected bind or rejected listener still open on next bind")
			}
			calls++
			return candidates[calls-1], nil
		})
		if err != nil || got != allowed || allowed.closed || calls != 3 {
			t.Fatalf("expected the original allowed listener, still open after three binds; got %v, %v (binds=%d)", got, err, calls)
		}
	})
	t.Run("exhaustion", func(t *testing.T) {
		var candidates []*cutoverListenerStub
		got, err := listenCutoverFixture("52788", func() (net.Listener, error) {
			if len(candidates) >= cutoverListenAttempts {
				t.Fatal("allocation exceeded its bound")
			}
			listener := &cutoverListenerStub{port: 52788}
			candidates = append(candidates, listener)
			return listener, nil
		})
		if got != nil || err == nil || len(candidates) != cutoverListenAttempts {
			t.Fatalf("expected bounded exhaustion; got %v, %v (binds=%d)", got, err, len(candidates))
		}
		for i, candidate := range candidates {
			if !candidate.closed {
				t.Fatalf("rejected listener %d was not closed", i)
			}
		}
	})
	t.Run("unset", func(t *testing.T) {
		listener := &cutoverListenerStub{port: 52788}
		calls := 0
		got, err := listenCutoverFixture("", func() (net.Listener, error) {
			calls++
			return listener, nil
		})
		if err != nil || got != listener || listener.closed || calls != 1 {
			t.Fatalf("expected first listener unchanged; got %v, %v (binds=%d)", got, err, calls)
		}
	})
	t.Run("invalid", func(t *testing.T) {
		got, err := listenCutoverFixture("52788,65536", func() (net.Listener, error) {
			t.Fatal("invalid denylist should fail before binding")
			return nil, nil
		})
		if got != nil || err == nil || !strings.Contains(err.Error(), fixtureDeniedPortsEnv) {
			t.Fatalf("expected invalid configuration error; got %v, %v", got, err)
		}
	})
}
