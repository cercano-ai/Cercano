package localauth

import (
	"bytes"
	"context"
	"crypto/elliptic"
	"crypto/tls"
	"errors"
	"net"
	"sync/atomic"
	"testing"
	"time"
)

func credentials(t *testing.T, role Role) HandshakeConfig {
	t.Helper()
	k := key(t, elliptic.P256())
	c := template(role)
	return HandshakeConfig{Certificate: issue(t, c, c, k.Public(), k), Signer: k, LocalPin: pinFor(t, k.Public()), Clock: func() time.Time { return start }, Timeout: time.Second}
}
func enrolled(c HandshakeConfig) EnrollmentLookup {
	return func(ctx context.Context, candidate []byte) (TrustedSPKI, error) {
		if !bytes.Equal(candidate, c.LocalPin.der) {
			return TrustedSPKI{}, errors.New("sensitive registry detail")
		}
		return c.LocalPin, nil
	}
}
func pair(t *testing.T, s, c HandshakeConfig, lookup EnrollmentLookup) (error, error) {
	t.Helper()
	a, b := net.Pipe()
	defer a.Close()
	defer b.Close()
	done := make(chan error, 1)
	go func() { _, err := ServerHandshake(context.Background(), a, s, lookup); done <- err }()
	cc, ce := ClientHandshake(context.Background(), b, c, s.LocalPin)
	se := <-done
	if ce == nil {
		if cc.ConnectionState().DidResume || cc.ConnectionState().Version != tls.VersionTLS13 {
			t.Error("not fresh TLS 1.3")
		}
	}
	return se, ce
}
func TestHandshakeSuccessAndRegistry(t *testing.T) {
	s, c := credentials(t, Server), credentials(t, Client)
	for i := 0; i < 2; i++ {
		if se, ce := pair(t, s, c, enrolled(c)); se != nil || ce != nil {
			t.Fatalf("handshake: %v %v", se, ce)
		}
	}
	for _, name := range []string{"unknown", "revoked", "key mismatch"} {
		t.Run(name, func(t *testing.T) {
			lookup := func(context.Context, []byte) (TrustedSPKI, error) {
				return TrustedSPKI{}, errors.New("sensitive " + name)
			}
			if name == "key mismatch" {
				lookup = enrolled(credentials(t, Client))
			}
			se, _ := pair(t, s, c, lookup)
			if se != ErrHandshake {
				t.Fatalf("unredacted or accepted: %v", se)
			}
		})
	}
}

// Use an adversarial TLS server to bypass local identity preflight and exercise
// the actual client certificate callback ordering, not merely config rejection.
func TestServerRejectionBeforeClientDisclosure(t *testing.T) {
	for _, name := range []string{"pin", "role", "expiry", "malformed", "proof"} {
		t.Run(name, func(t *testing.T) {
			s, c := credentials(t, Server), credentials(t, Client)
			pin := s.LocalPin
			switch name {
			case "pin":
				pin = credentials(t, Server).LocalPin
			case "role":
				s = credentials(t, Client)
				pin = s.LocalPin
			case "expiry":
				c.Clock = func() time.Time { return start.Add(time.Hour) }
			case "malformed":
				s.Certificate = []byte{1, 2, 3}
			case "proof":
				s.Signer = credentials(t, Server).Signer
			}
			// The client identity must remain locally valid in the expiry case.
			cfg, err := clientTLS(c, pin)
			if name == "expiry" {
				c.Clock = func() time.Time { return start }
				cfg, err = clientTLS(c, pin)
				cfg.VerifyConnection = func(st tls.ConnectionState) error { return peer(st, pin, Server, start.Add(time.Hour)) }
			}
			if err != nil {
				t.Fatal(err)
			}
			var calls atomic.Int32
			original := cfg.GetClientCertificate
			cfg.GetClientCertificate = func(r *tls.CertificateRequestInfo) (*tls.Certificate, error) { calls.Add(1); return original(r) }
			a, b := net.Pipe()
			defer a.Close()
			defer b.Close()
			a.SetDeadline(time.Now().Add(time.Second))
			b.SetDeadline(time.Now().Add(time.Second))
			done := make(chan struct{})
			go func() {
				defer close(done)
				defer a.Close()
				sc := baseTLS(s)
				sc.ClientAuth = tls.RequireAnyClientCert
				sc.Certificates = []tls.Certificate{{Certificate: [][]byte{s.Certificate}, PrivateKey: s.Signer}}
				_ = tls.Server(a, sc).Handshake()
			}()
			if tls.Client(b, cfg).Handshake() == nil {
				t.Error("accepted server")
			}
			b.Close()
			<-done
			if calls.Load() != 0 {
				t.Fatal("client certificate callback ran before server proof")
			}
		})
	}
}

func TestClientRoleRejectedOverTLS(t *testing.T) {
	s, c := credentials(t, Server), credentials(t, Server)
	a, b := net.Pipe()
	defer a.Close()
	defer b.Close()
	done := make(chan error, 1)
	go func() { _, err := ServerHandshake(context.Background(), a, s, enrolled(c)); done <- err }()
	cfg := baseTLS(c)
	cfg.InsecureSkipVerify = true
	cfg.VerifyConnection = func(st tls.ConnectionState) error { return peer(st, s.LocalPin, Server, start) }
	cfg.Certificates = []tls.Certificate{{Certificate: [][]byte{c.Certificate}, PrivateKey: c.Signer}}
	b.SetDeadline(time.Now().Add(time.Second))
	_ = tls.Client(b, cfg).Handshake()
	if err := <-done; err != ErrHandshake {
		t.Fatalf("role accepted: %v", err)
	}
}

func TestHandshakeCancellationTimeoutAndOwnership(t *testing.T) {
	for _, cancelled := range []bool{false, true} {
		t.Run(map[bool]string{false: "timeout", true: "cancelled"}[cancelled], func(t *testing.T) {
			c, s := credentials(t, Client), credentials(t, Server)
			c.Timeout = 20 * time.Millisecond
			ctx, cancel := context.WithCancel(context.Background())
			defer cancel()
			if cancelled {
				cancel()
			}
			a, b := net.Pipe()
			defer b.Close()
			begin := time.Now()
			conn, err := ClientHandshake(ctx, a, c, s.LocalPin)
			if conn != nil || err != ErrHandshake || time.Since(begin) > time.Second {
				t.Fatalf("not bounded/redacted: %v", err)
			}
			b.SetReadDeadline(time.Now().Add(time.Second))
			if _, err = b.Read(make([]byte, 1)); err == nil {
				t.Fatal("failed connection not closed")
			}
		})
	}
	c := credentials(t, Client)
	c.Signer = credentials(t, Client).Signer
	a, b := net.Pipe()
	defer b.Close()
	if _, err := ClientHandshake(context.Background(), a, c, c.LocalPin); err != ErrHandshakeConfig {
		t.Fatalf("signer mismatch: %v", err)
	}
}

func TestResumptionDisabledAndRejected(t *testing.T) {
	c, s := credentials(t, Client), credentials(t, Server)
	cfg, err := clientTLS(c, s.LocalPin)
	if err != nil {
		t.Fatal(err)
	}
	if !cfg.SessionTicketsDisabled || cfg.ClientSessionCache != nil || cfg.MinVersion != tls.VersionTLS13 || cfg.MaxVersion != tls.VersionTLS13 {
		t.Fatal("unsafe TLS settings")
	}
	if err := cfg.VerifyConnection(tls.ConnectionState{Version: tls.VersionTLS13, DidResume: true}); err != ErrHandshake {
		t.Fatal("resumption accepted")
	}
	// A cache-capable client attempts two connections to the production server.
	// Tickets must never be issued, and enrollment is consulted on both handshakes.
	var checks atomic.Int32
	cache := tls.NewLRUClientSessionCache(2)
	for i := 0; i < 2; i++ {
		a, b := net.Pipe()
		done := make(chan error, 1)
		go func() {
			_, err := ServerHandshake(context.Background(), a, s, func(ctx context.Context, p []byte) (TrustedSPKI, error) { checks.Add(1); return enrolled(c)(ctx, p) })
			done <- err
		}()
		config, _ := clientTLS(c, s.LocalPin)
		config.SessionTicketsDisabled = false
		config.ClientSessionCache = cache
		config.ServerName = "synthetic"
		cc := tls.Client(b, config)
		if err := cc.Handshake(); err != nil {
			t.Fatal(err)
		}
		if err := <-done; err != nil {
			t.Fatal(err)
		}
		if cc.ConnectionState().DidResume {
			t.Fatal("resumed")
		}
		a.Close()
		b.Close()
	}
	if checks.Load() != 2 {
		t.Fatal("fresh enrollment skipped")
	}
	if _, ok := cache.Get("synthetic"); ok {
		t.Fatal("server issued ticket")
	}
}

func TestServerMustRequestClientIdentity(t *testing.T) {
	s, c := credentials(t, Server), credentials(t, Client)
	a, b := net.Pipe()
	defer a.Close()
	defer b.Close()
	done := make(chan error, 1)
	go func() {
		cfg := baseTLS(s)
		cfg.Certificates = []tls.Certificate{{Certificate: [][]byte{s.Certificate}, PrivateKey: s.Signer}}
		done <- tls.Server(a, cfg).Handshake()
	}()
	conn, err := ClientHandshake(context.Background(), b, c, s.LocalPin)
	if conn != nil || err != ErrHandshake {
		t.Fatalf("non-mutual handshake accepted: %v", err)
	}
	<-done
}
