package service

import (
	"bytes"
	"context"
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/rand"
	"crypto/x509"
	"crypto/x509/pkix"
	"errors"
	"fmt"
	"math/big"
	"net"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"cercano/source/computeruse/internal/broker"
	"cercano/source/computeruse/localauth"
	"google.golang.org/grpc/credentials"
	"google.golang.org/grpc/metadata"
	"google.golang.org/grpc/peer"
)

// Real synthetic credential handshakes; fake preflight is NOT native proof.
func bridgeCredentials(t *testing.T, role localauth.Role) localauth.HandshakeConfig {
	t.Helper()
	k, err := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
	if err != nil {
		t.Fatal(err)
	}
	now := time.Now().UTC().Truncate(time.Second)
	eku := x509.ExtKeyUsageClientAuth
	if role == localauth.Server {
		eku = x509.ExtKeyUsageServerAuth
	}
	cert := &x509.Certificate{SerialNumber: big.NewInt(1), Subject: pkix.Name{CommonName: "ignored-label"}, NotBefore: now.Add(-time.Hour), NotAfter: now.Add(time.Hour), KeyUsage: x509.KeyUsageDigitalSignature, ExtKeyUsage: []x509.ExtKeyUsage{eku}}
	der, err := x509.CreateCertificate(rand.Reader, cert, cert, &k.PublicKey, k)
	if err != nil {
		t.Fatal(err)
	}
	spki, err := x509.MarshalPKIXPublicKey(&k.PublicKey)
	if err != nil {
		t.Fatal(err)
	}
	pin, err := localauth.NewTrustedSPKI(spki)
	if err != nil {
		t.Fatal(err)
	}
	return localauth.HandshakeConfig{Certificate: der, Signer: k, LocalPin: pin, Clock: func() time.Time { return now }, Timeout: time.Second}
}
func bridgeHandshake(t *testing.T, s, c localauth.HandshakeConfig) (localauth.TransportIdentity, localauth.TransportIdentity) {
	t.Helper()
	pre := func(context.Context, net.Conn) error { return nil }
	sc, err := localauth.NewServerCredentials(s, func(context.Context, []byte) (localauth.TrustedSPKI, error) { return c.LocalPin, nil }, pre)
	if err != nil {
		t.Fatal(err)
	}
	cc, err := localauth.NewClientCredentials(c, s.LocalPin, pre)
	if err != nil {
		t.Fatal(err)
	}
	a, b := net.Pipe()
	defer a.Close()
	defer b.Close()
	type result struct {
		info credentials.AuthInfo
		err  error
	}
	done := make(chan result, 1)
	go func() { _, info, e := sc.ServerHandshake(a); done <- result{info, e} }()
	_, ci, err := cc.ClientHandshake(context.Background(), "ignored-authority", b)
	if err != nil {
		t.Fatal(err)
	}
	sr := <-done
	if sr.err != nil {
		t.Fatal(sr.err)
	}
	return sr.info.(localauth.TransportIdentity), ci.(localauth.TransportIdentity)
}

type forgedAuth struct{}

func (forgedAuth) AuthType() string { return "localauth" }
func evidence(info credentials.AuthInfo) context.Context {
	return peer.NewContext(context.Background(), &peer.Peer{AuthInfo: info})
}

func TestLocalAuthBridge(t *testing.T) {
	s, c := bridgeCredentials(t, localauth.Server), bridgeCredentials(t, localauth.Client)
	server, client := bridgeHandshake(t, s, c)
	fresh, _ := bridgeHandshake(t, s, c)
	binding, ok := server.ServerBinding()
	if !ok || binding == (localauth.TransportBinding{}) {
		t.Fatal("missing binding")
	}
	copied := server
	copyBinding, _ := copied.ServerBinding()
	freshBinding, _ := fresh.ServerBinding()
	if copyBinding != binding || freshBinding == binding || !bytes.Equal(server.PeerSPKI(), fresh.PeerSPKI()) {
		t.Fatal("not per transport")
	}
	if _, ok := client.ServerBinding(); ok {
		t.Fatal("client authorizes server")
	}
	if fmt.Sprintf("%#v", binding) != "[redacted transport binding]" || fmt.Sprintf("%+v", server) != "[redacted transport identity]" {
		t.Fatal("format leaks")
	}
	key := server.PeerSPKI()
	key[0] ^= 1
	if bytes.Equal(key, server.PeerSPKI()) {
		t.Fatal("SPKI aliases")
	}
	if r, e := NewLocalAuthResolver(nil); r != nil || e != ErrConfig {
		t.Fatal("nil callback")
	}
	_, _, attachment := setup(t, func(context.Context, broker.Request) ([]byte, error) { return nil, nil }, 20, time.Minute)
	var count atomic.Int32
	resolver, err := NewLocalAuthResolver(func(_ context.Context, key []byte, b localauth.TransportBinding) (*broker.Attachment, error) {
		count.Add(1)
		if !bytes.Equal(key, server.PeerSPKI()) {
			t.Error("wrong key")
		}
		key[0] ^= 1
		if b != binding {
			return nil, ErrDenied
		}
		return attachment, nil
	})
	if err != nil {
		t.Fatal(err)
	}
	var nilIdentity *localauth.TransportIdentity
	for _, ctx := range []context.Context{nil, context.Background(), peer.NewContext(context.Background(), nil), evidence(nil), evidence(forgedAuth{}), evidence(localauth.TransportIdentity{}), evidence(nilIdentity), evidence(client), metadata.NewIncomingContext(context.Background(), metadata.Pairs("authorization", "localauth", "client", "ignored-label"))} {
		if a, e := resolver(ctx); a != nil || e != ErrUnauthenticated {
			t.Fatal("forged evidence accepted", e)
		}
	}
	if count.Load() != 0 {
		t.Fatal("lookup on invalid evidence")
	}
	ctx := metadata.NewIncomingContext(evidence(server), metadata.Pairs("authorization", "substitute", ":authority", "substitute", "client", "substitute"))
	var wg sync.WaitGroup
	for i := 0; i < 32; i++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			if a, e := resolver(ctx); a != attachment || e != nil {
				t.Error("resolution failed", e)
			}
		}()
	}
	wg.Wait()
	if count.Load() != 32 {
		t.Fatal("cached or missing revalidation")
	}
	if a, e := resolver(evidence(fresh)); a != nil || e != ErrDenied {
		t.Fatal("new transport revived binding")
	}
	if !bytes.Equal(copied.PeerSPKI(), server.PeerSPKI()) {
		t.Fatal("callback mutated evidence")
	}
}

func TestLocalAuthBridgeFailures(t *testing.T) {
	server, _ := bridgeHandshake(t, bridgeCredentials(t, localauth.Server), bridgeCredentials(t, localauth.Client))
	for _, tc := range []struct{ input, want error }{
		{nil, ErrUnauthenticated},
		{fmt.Errorf("secret: %w", ErrUnauthenticated), ErrUnauthenticated},
		{fmt.Errorf("secret: %w", ErrDenied), ErrDenied},
		{fmt.Errorf("secret: %w", broker.ErrDenied), ErrDenied},
		{fmt.Errorf("secret: %w", broker.ErrIncompatible), broker.ErrIncompatible},
		{errors.New("secret arbitrary error"), ErrResolution},
	} {
		r, _ := NewLocalAuthResolver(func(context.Context, []byte, localauth.TransportBinding) (*broker.Attachment, error) {
			return nil, tc.input
		})
		if a, e := r(evidence(server)); a != nil || e != tc.want {
			t.Fatalf("error not static: %v", e)
		}
	}
}
