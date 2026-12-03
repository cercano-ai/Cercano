package ui

import (
	"fmt"
	"net"
	"os"
	"strconv"
	"strings"
	"testing"
)

const closeJourneyDeniedPortsEnv = "CERCANO_TEST_DENIED_LOOPBACK_PORTS"

// Match the cutover fixture's bounded allocation: binding can succeed even
// when the qualification profile denies outbound connections to that port.
func listenUIFixture() (net.Listener, error) {
	return allocateUIFixtureListener(os.Getenv(closeJourneyDeniedPortsEnv), func() (net.Listener, error) {
		return net.Listen("tcp", "127.0.0.1:0")
	})
}

func allocateUIFixtureListener(csv string, listen func() (net.Listener, error)) (net.Listener, error) {
	const attempts = 32
	denied := make(map[int]bool)
	if csv != "" {
		for _, field := range strings.Split(csv, ",") {
			port, err := strconv.ParseUint(field, 10, 16)
			if err != nil || port == 0 {
				return nil, fmt.Errorf("%s: invalid port %q", closeJourneyDeniedPortsEnv, field)
			}
			denied[int(port)] = true
		}
	}
	for range attempts {
		lis, err := listen()
		if err != nil {
			return nil, fmt.Errorf("bind UI fixture on 127.0.0.1:0: %w", err)
		}
		addr := lis.Addr().(*net.TCPAddr)
		if !denied[addr.Port] {
			return lis, nil
		}
		if err := lis.Close(); err != nil {
			return nil, fmt.Errorf("close denied UI fixture listener on %s: %w", addr, err)
		}
	}
	return nil, fmt.Errorf("UI fixture on 127.0.0.1:0: all %d listener allocations matched %s", attempts, closeJourneyDeniedPortsEnv)
}

type uiFixtureListenerStub struct {
	net.Listener
	addr   net.TCPAddr
	closed bool
}

func (l *uiFixtureListenerStub) Addr() net.Addr { return &l.addr }
func (l *uiFixtureListenerStub) Close() error   { l.closed = true; return nil }

func TestUIFixtureListenerSkipsDeniedPort(t *testing.T) {
	blocked := &uiFixtureListenerStub{addr: net.TCPAddr{Port: 52788}}
	allowed := &uiFixtureListenerStub{addr: net.TCPAddr{Port: 52789}}
	calls := 0
	got, err := allocateUIFixtureListener("52788", func() (net.Listener, error) {
		calls++
		switch calls {
		case 1:
			return blocked, nil
		case 2:
			if !blocked.closed {
				t.Fatal("blocked listener still open on retry")
			}
			return allowed, nil
		default:
			t.Fatal("unexpected bind after selecting an allowed listener")
			return nil, nil
		}
	})
	if err != nil || got != allowed || allowed.closed || calls != 2 {
		t.Fatalf("expected the original allowed listener still open after two binds; got %v, %v (binds=%d)", got, err, calls)
	}
}
