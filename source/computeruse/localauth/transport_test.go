package localauth

import (
	"bytes"
	"context"
	"crypto/tls"
	"errors"
	"io"
	"net"
	"sync/atomic"
	"syscall"
	"testing"
	"time"

	"google.golang.org/grpc"
	grpccredentials "google.golang.org/grpc/credentials"
	"google.golang.org/grpc/health"
	healthpb "google.golang.org/grpc/health/grpc_health_v1"
	grpcpeer "google.golang.org/grpc/peer"
	"google.golang.org/grpc/test/bufconn"
)

// All checkers and streams here are synthetic. These tests prove ordering and
// TLS/gRPC integration, NOT native endpoint protection or application authority.
func fakeNative(context.Context, net.Conn) error { return nil }

func adapters(t *testing.T, s, c HandshakeConfig, check NativePreflight) (grpccredentials.TransportCredentials, grpccredentials.TransportCredentials) {
	t.Helper()
	sc, err := NewServerCredentials(s, enrolled(c), check)
	if err != nil {
		t.Fatal(err)
	}
	cc, err := NewClientCredentials(c, s.LocalPin, check)
	if err != nil {
		t.Fatal(err)
	}
	return sc, cc
}

func TestTransportFreshIdentity(t *testing.T) {
	s, c := credentials(t, Server), credentials(t, Client)
	var checks atomic.Int32
	sc, cc := adapters(t, s, c, func(context.Context, net.Conn) error { checks.Add(1); return nil })
	for i := 0; i < 2; i++ {
		a, b := net.Pipe()
		done := make(chan error, 1)
		go func() {
			conn, info, err := sc.ServerHandshake(a)
			if err == nil {
				id, ok := info.(TransportIdentity)
				if !ok || !bytes.Equal(id.PeerSPKI(), c.LocalPin.der) {
					t.Error("wrong server identity")
				}
				if conn.(*tls.Conn).ConnectionState().DidResume {
					t.Error("resumed")
				}
			}
			done <- err
		}()
		conn, info, err := cc.ClientHandshake(context.Background(), "untrusted-resolver-name", b)
		if err != nil {
			t.Fatal(err)
		}
		if err := <-done; err != nil {
			t.Fatal(err)
		}
		id := info.(TransportIdentity)
		if id.AuthType() != "localauth" || id.SecurityLevel != grpccredentials.PrivacyAndIntegrity || !bytes.Equal(id.PeerSPKI(), s.LocalPin.der) {
			t.Fatal("wrong client identity")
		}
		copy := id.PeerSPKI()
		copy[0] ^= 1
		if bytes.Equal(copy, id.PeerSPKI()) {
			t.Fatal("identity aliases caller bytes")
		}
		state := conn.(*tls.Conn).ConnectionState()
		if state.DidResume || state.Version != tls.VersionTLS13 || state.NegotiatedProtocol != "h2" {
			t.Fatal("not fresh TLS 1.3/h2")
		}
		a.Close()
		b.Close()
	}
	if checks.Load() != 4 {
		t.Fatal("preflight not per stream")
	}
}

func TestTransportConfigurationCloneOverride(t *testing.T) {
	s, c := credentials(t, Server), credentials(t, Client)
	if _, err := NewClientCredentials(c, s.LocalPin, nil); err != ErrHandshakeConfig {
		t.Fatal(err)
	}
	if _, err := NewServerCredentials(s, enrolled(c), nil); err != ErrHandshakeConfig {
		t.Fatal(err)
	}
	if _, err := NewServerCredentials(s, nil, fakeNative); err != ErrHandshakeConfig {
		t.Fatal(err)
	}
	_, cc := adapters(t, s, c, fakeNative)
	original := cc.(*transportCredentials)
	clone := cc.Clone().(*transportCredentials)
	c.Certificate[0] ^= 1
	if bytes.Equal(c.Certificate, original.config.Certificate) {
		t.Fatal("constructor aliases certificate")
	}
	clone.config.Certificate[0] ^= 1
	clone.config.LocalPin.der[0] ^= 1
	clone.serverPin.der[0] ^= 1
	if bytes.Equal(clone.config.Certificate, original.config.Certificate) || bytes.Equal(clone.config.LocalPin.der, original.config.LocalPin.der) || bytes.Equal(clone.serverPin.der, original.serverPin.der) {
		t.Fatal("clone aliases configuration")
	}
	for _, name := range []string{"", "other"} {
		if cc.OverrideServerName(name) != ErrHandshakeConfig {
			t.Fatal("override accepted")
		}
	}
	if cc.Info().ServerName != "" {
		t.Fatal("override mutated info")
	}
	a, b := net.Pipe()
	defer b.Close()
	conn, info, err := cc.ServerHandshake(a)
	if conn != nil || info != nil || err != ErrHandshakeConfig {
		t.Fatal("wrong role accepted")
	}
	if _, err := b.Read(make([]byte, 1)); err == nil {
		t.Fatal("raw not closed")
	}
}

func TestTransportPreflightFailureAndTimeout(t *testing.T) {
	for _, server := range []bool{false, true} {
		for _, timeout := range []bool{false, true} {
			s, c := credentials(t, Server), credentials(t, Client)
			s.Timeout = 20 * time.Millisecond
			c.Timeout = s.Timeout
			checker := func(ctx context.Context, raw net.Conn) error {
				if timeout {
					<-ctx.Done()
				}
				return errors.New("sensitive native detail")
			}
			sc, cc := adapters(t, s, c, checker)
			a, b := net.Pipe()
			begin := time.Now()
			var conn net.Conn
			var info grpccredentials.AuthInfo
			var err error
			if server {
				conn, info, err = sc.ServerHandshake(a)
			} else {
				conn, info, err = cc.ClientHandshake(context.Background(), "", a)
			}
			if conn != nil || info != nil || err != ErrHandshake || time.Since(begin) > time.Second {
				t.Fatal("unbounded or unredacted failure", err)
			}
			// No TLS byte may precede the checker, and failure closes the stream.
			b.SetReadDeadline(time.Now().Add(time.Second))
			n, e := b.Read(make([]byte, 1))
			b.Close()
			if n != 0 || e == nil {
				t.Fatal("TLS before preflight or unclosed raw")
			}
		}
	}
}

func TestTransportGRPCAdmission(t *testing.T) {
	for _, failure := range []string{"none", "client preflight", "server preflight", "pin", "enrollment"} {
		t.Run(failure, func(t *testing.T) {
			s, c := credentials(t, Server), credentials(t, Client)
			var clientChecks, serverChecks, calls atomic.Int32
			check := func(counter *atomic.Int32, reject bool) NativePreflight {
				return func(context.Context, net.Conn) error {
					counter.Add(1)
					if reject {
						return errors.New("private native failure")
					}
					return nil
				}
			}
			lookup := enrolled(c)
			if failure == "enrollment" {
				lookup = func(context.Context, []byte) (TrustedSPKI, error) {
					return TrustedSPKI{}, errors.New("private enrollment failure")
				}
			}
			sc, err := NewServerCredentials(s, lookup, check(&serverChecks, failure == "server preflight"))
			if err != nil {
				t.Fatal(err)
			}
			pin := s.LocalPin
			if failure == "pin" {
				pin = credentials(t, Server).LocalPin
			}
			cc, err := NewClientCredentials(c, pin, check(&clientChecks, failure == "client preflight"))
			if err != nil {
				t.Fatal(err)
			}
			listener := bufconn.Listen(64 * 1024)
			gs := grpc.NewServer(grpc.Creds(sc), grpc.UnaryInterceptor(func(ctx context.Context, req any, info *grpc.UnaryServerInfo, handler grpc.UnaryHandler) (any, error) {
				calls.Add(1)
				p, ok := grpcpeer.FromContext(ctx)
				if !ok {
					t.Error("missing peer")
				} else if id, ok := p.AuthInfo.(TransportIdentity); !ok || !bytes.Equal(id.PeerSPKI(), c.LocalPin.der) {
					t.Error("missing transport identity")
				}
				// Test health service only; this is not a desktop authorization gate.
				return handler(ctx, req)
			}))
			healthpb.RegisterHealthServer(gs, health.NewServer())
			done := make(chan struct{})
			go func() { defer close(done); _ = gs.Serve(listener) }()
			defer func() { gs.Stop(); listener.Close(); <-done }()
			for i := 0; i < 2; i++ {
				channel, err := grpc.NewClient("passthrough:///synthetic", grpc.WithTransportCredentials(cc.Clone()), grpc.WithContextDialer(func(ctx context.Context, _ string) (net.Conn, error) { return listener.DialContext(ctx) }))
				if err != nil {
					t.Fatal(err)
				}
				ctx, cancel := context.WithTimeout(context.Background(), 500*time.Millisecond)
				_, err = healthpb.NewHealthClient(channel).Check(ctx, &healthpb.HealthCheckRequest{})
				cancel()
				channel.Close()
				if (err == nil) != (failure == "none") {
					t.Fatalf("RPC result: %v", err)
				}
			}
			if failure == "none" {
				if calls.Load() != 2 || clientChecks.Load() != 2 || serverChecks.Load() != 2 {
					t.Fatalf("calls/checks: %d/%d/%d", calls.Load(), clientChecks.Load(), serverChecks.Load())
				}
			} else if calls.Load() != 0 {
				t.Fatal("application called after failed admission")
			}
		})
	}
}

func TestTransportTLSFailuresAreStatic(t *testing.T) {
	for _, failure := range []string{"pin", "enrollment"} {
		t.Run(failure, func(t *testing.T) {
			s, c := credentials(t, Server), credentials(t, Client)
			sc, cc := adapters(t, s, c, fakeNative)
			if failure == "pin" {
				cc.(*transportCredentials).serverPin = credentials(t, Server).LocalPin
			} else {
				sc.(*transportCredentials).lookup = func(context.Context, []byte) (TrustedSPKI, error) {
					return TrustedSPKI{}, errors.New("sensitive enrollment detail")
				}
			}
			a, b := net.Pipe()
			defer a.Close()
			defer b.Close()
			done := make(chan error, 1)
			go func() {
				conn, info, err := sc.ServerHandshake(a)
				if err != nil && (conn != nil || info != nil) {
					t.Error("partial server identity")
				}
				done <- err
			}()
			conn, info, ce := cc.ClientHandshake(context.Background(), "", b)
			se := <-done
			if se != ErrHandshake {
				t.Fatalf("server error: %v", se)
			}
			if failure == "pin" && (ce != ErrHandshake || conn != nil || info != nil) {
				t.Fatalf("client error/partial identity: %v", ce)
			}
			// TLS client completion alone need not acknowledge server enrollment admission.
		})
	}
}

// No descriptor or socket is created: only the syscall.Conn capability is synthetic.
type syntheticSyscallPipe struct {
	net.Conn
	raw   syscall.RawConn
	err   error
	calls int
}

func (c *syntheticSyscallPipe) SyscallConn() (syscall.RawConn, error) {
	c.calls++
	return c.raw, c.err
}

type syntheticRawConn struct{ syscall.RawConn }

func TestTransportSyscallConn(t *testing.T) {
	for _, capable := range []bool{false, true} {
		name := "plain-pipe"
		if capable {
			name = "syscall-pipe"
		}
		t.Run(name, func(t *testing.T) {
			s, c := credentials(t, Server), credentials(t, Client)
			sc, cc := adapters(t, s, c, fakeNative)
			a, b := net.Pipe()
			defer a.Close()
			defer b.Close()
			raws := []net.Conn{a, b}
			probes := []*syntheticSyscallPipe{
				{Conn: a, raw: &syntheticRawConn{}},
				{Conn: b, raw: &syntheticRawConn{}},
			}
			if capable {
				raws[0], raws[1] = probes[0], probes[1]
			}
			type result struct {
				conn net.Conn
				err  error
			}
			done := make(chan result, 1)
			go func() { conn, _, err := sc.ServerHandshake(raws[0]); done <- result{conn, err} }()
			client, _, err := cc.ClientHandshake(context.Background(), "", raws[1])
			if err != nil {
				t.Fatal(err)
			}
			server := <-done
			if server.err != nil {
				t.Fatal(server.err)
			}
			conns := []net.Conn{server.conn, client}
			for i, conn := range conns {
				sys, ok := conn.(syscall.Conn)
				if ok != capable {
					t.Fatalf("endpoint %d: syscall.Conn = %v, want %v", i, ok, capable)
				}
				if capable {
					for _, wantErr := range []error{nil, errors.New("synthetic syscall failure")} {
						probes[i].err = wantErr
						got, err := sys.SyscallConn()
						if got != probes[i].raw || err != wantErr {
							t.Fatal("SyscallConn did not delegate result/error")
						}
					}
					if probes[i].calls != 2 {
						t.Fatal("SyscallConn did not delegate calls")
					}
				}
				if err := conn.SetDeadline(time.Now().Add(time.Second)); err != nil {
					t.Fatal(err)
				}
			}
			// Both endpoints must still read and write through authenticated TLS.
			for i, writer := range conns {
				payload := []byte("authenticated payload")
				written := make(chan error, 1)
				go func() { _, err := writer.Write(payload); written <- err }()
				got := make([]byte, len(payload))
				if _, err := io.ReadFull(conns[1-i], got); err != nil {
					t.Fatal(err)
				}
				if err := <-written; err != nil {
					t.Fatal(err)
				}
				if !bytes.Equal(got, payload) {
					t.Fatal("TLS payload mismatch")
				}
			}
			for i, conn := range conns {
				// Drain close-notify on the synchronous pipe.
				drained := make(chan struct{})
				go func() { _, _ = conns[1-i].Read(make([]byte, 1)); close(drained) }()
				_ = conn.Close()
				<-drained
				if _, err := raws[i].Write([]byte("closed")); !errors.Is(err, io.ErrClosedPipe) {
					t.Fatalf("endpoint %d: raw stream not closed: %v", i, err)
				}
			}
		})
	}
}
