package agentclient

import (
	"errors"
	"fmt"
	"net"
	"os"
	"strconv"
	"strings"
	"testing"
)

const pinnedFixtureDeniedPortsEnv = "CERCANO_TEST_DENIED_LOOPBACK_PORTS"

// Match the cutover fixture's bounded allocation: binding can succeed even
// when the qualification profile denies outbound connections to that port.
// A loopback bind can succeed even if qualification denies dialing that port.
func listenPinnedFixture() (net.Listener, error) {
	return allocatePinnedFixtureListener(os.Getenv(pinnedFixtureDeniedPortsEnv), func() (net.Listener, error) {
		return net.Listen("tcp", "127.0.0.1:0")
	})
}

func allocatePinnedFixtureListener(csv string, listen func() (net.Listener, error)) (net.Listener, error) {
	const attempts = 32
	denied := make(map[int]bool)
	if csv != "" {
		for _, field := range strings.Split(csv, ",") {
			port, err := strconv.ParseUint(field, 10, 16)
			if err != nil || port == 0 {
				return nil, fmt.Errorf("%s: invalid port %q", pinnedFixtureDeniedPortsEnv, field)
			}
			denied[int(port)] = true
		}
	}
	for range attempts {
		lis, err := listen()
		if err != nil {
			return nil, fmt.Errorf("bind pinned fixture on 127.0.0.1:0: %w", err)
		}
		addr := lis.Addr().(*net.TCPAddr)
		if !denied[addr.Port] {
			return lis, nil
		}
		if err := lis.Close(); err != nil {
			return nil, fmt.Errorf("close denied pinned fixture listener on %s: %w", addr, err)
		}
	}
	return nil, fmt.Errorf("pinned fixture on 127.0.0.1:0: all %d listener allocations matched %s", attempts, pinnedFixtureDeniedPortsEnv)
}

type pinnedFixtureListenerStub struct {
	net.Listener
	addr   net.TCPAddr
	closed bool
}

func (l *pinnedFixtureListenerStub) Addr() net.Addr { return &l.addr }
func (l *pinnedFixtureListenerStub) Close() error   { l.closed = true; return nil }

func TestPinnedFixtureListenerSkipsDeniedPort(t *testing.T) {
	blocked := &pinnedFixtureListenerStub{addr: net.TCPAddr{Port: 52788}}
	allowed := &pinnedFixtureListenerStub{addr: net.TCPAddr{Port: 52789}}
	calls := 0
	got, err := allocatePinnedFixtureListener("52788", func() (net.Listener, error) {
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

func TestPinnedFixtureListenerStopsOnBindError(t *testing.T) {
	bindErr := errors.New("fixture bind failed")
	calls := 0
	got, err := allocatePinnedFixtureListener("52788", func() (net.Listener, error) {
		calls++
		return nil, bindErr
	})
	if got != nil || !errors.Is(err, bindErr) || calls != 1 {
		t.Fatalf("expected the first bind error without retry; got %v, %v (binds=%d)", got, err, calls)
	}
}

func TestPinnedFixtureListenerBoundsDeniedAllocations(t *testing.T) {
	const wantAttempts = 32
	var listeners []*pinnedFixtureListenerStub
	got, err := allocatePinnedFixtureListener("52788", func() (net.Listener, error) {
		if len(listeners) >= wantAttempts {
			t.Fatal("too many attempts for blocked allocations")
		}
		listener := &pinnedFixtureListenerStub{addr: net.TCPAddr{Port: 52788}}
		listeners = append(listeners, listener)
		return listener, nil
	})
	if got != nil || err == nil || len(listeners) != wantAttempts {
		t.Fatalf("expected exhaustion; got %v, %v (binds=%d)", got, err, len(listeners))
	}
	for i, listener := range listeners {
		if !listener.closed {
			t.Fatalf("blocked listener %d not closed", i)
		}
	}
}
