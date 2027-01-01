package localauth

import (
	"bytes"
	"context"
	"crypto"
	"crypto/tls"
	"crypto/x509"
	"errors"
	"net"
	"time"
)

var (
	ErrHandshakeConfig = errors.New("localauth: invalid handshake configuration")
	ErrHandshake       = errors.New("localauth: handshake rejected")
)

// EnrollmentLookup must consult a current trusted enrollment source, reject
// unknown/revoked/inconsistent entries and return the exact protected SPKI.
// candidate is untrusted lookup material, NEVER authority to enroll. The callback
// must honor ctx, be bounded, and return no success from a stale active snapshot.
// Registry freshness and atomic revocation/dispatch fencing remain composition
// obligations, including after this handshake and on every attachment/RPC.
type EnrollmentLookup func(ctx context.Context, candidate []byte) (TrustedSPKI, error)

// HandshakeConfig has no policy defaults. Identity and signer are supplied by
// trusted composition; no keys are generated, loaded from stores, or renewed.
// Inputs and dependencies must not be concurrently mutated. Clock and signer
// must be bounded; Go cannot interrupt a blocked signer or callback.
type HandshakeConfig struct {
	Certificate []byte
	Signer      crypto.Signer
	LocalPin    TrustedSPKI
	Clock       func() time.Time
	Timeout     time.Duration
}

func (c HandshakeConfig) local(role Role) (*tls.Certificate, error) {
	if c.Signer == nil || c.Clock == nil || c.Timeout <= 0 {
		return nil, ErrHandshakeConfig
	}
	if ValidateCertificate(c.Certificate, c.LocalPin, role, c.Clock()) != nil {
		return nil, ErrHandshakeConfig
	}
	pub, err := x509.MarshalPKIXPublicKey(c.Signer.Public())
	if err != nil || !bytes.Equal(pub, c.LocalPin.der) {
		return nil, ErrHandshakeConfig
	}
	return &tls.Certificate{Certificate: [][]byte{bytes.Clone(c.Certificate)}, PrivateKey: c.Signer}, nil
}

func baseTLS(c HandshakeConfig) *tls.Config {
	return &tls.Config{MinVersion: tls.VersionTLS13, MaxVersion: tls.VersionTLS13,
		SessionTicketsDisabled: true, ClientSessionCache: nil, NextProtos: []string{"h2"}, Time: c.Clock}
}

func peer(state tls.ConnectionState, pin TrustedSPKI, role Role, now time.Time) error {
	if state.Version != tls.VersionTLS13 || state.DidResume || state.NegotiatedProtocol != "h2" || len(state.PeerCertificates) != 1 {
		return ErrHandshake
	}
	if ValidateCertificate(state.PeerCertificates[0].Raw, pin, role, now) != nil {
		return ErrHandshake
	}
	return nil
}

// ClientHandshake takes ownership of an already-protected connected stream on
// entry (including failure). Success transfers ownership to the returned TLS
// connection; failure closes the raw stream, never returning partial identity.
// Native endpoint/peer checks MUST precede this call. No roots, names, fallback,
// onboarding, listener or application enrollment messages are involved.
// Success is transport identity only, NOT desktop permission, an attachment or
// dispatch authority. The client finishing does not acknowledge server admission;
// a separately authorized application exchange is still required.
func ClientHandshake(ctx context.Context, raw net.Conn, c HandshakeConfig, serverPin TrustedSPKI) (*tls.Conn, error) {
	provided := false
	conn, err := handshake(ctx, raw, c, func(context.Context) (*tls.Config, error) {
		cfg, err := clientTLS(c, serverPin)
		if err != nil {
			return nil, err
		}
		get := cfg.GetClientCertificate
		cfg.GetClientCertificate = func(r *tls.CertificateRequestInfo) (*tls.Certificate, error) {
			cert, err := get(r)
			provided = err == nil
			return cert, err
		}
		return cfg, nil
	}, true)
	if err == nil && !provided {
		_ = raw.Close()
		return nil, ErrHandshake
	}
	return conn, err
}

func clientTLS(c HandshakeConfig, serverPin TrustedSPKI) (*tls.Config, error) {
	cert, err := c.local(Client)
	if err != nil || len(serverPin.der) == 0 {
		return nil, ErrHandshakeConfig
	}
	cfg := baseTLS(c)
	// Deliberately replace PKI validation with the exact protected pin/profile;
	// never fall back to system roots. VerifyConnection also refuses resumption.
	cfg.InsecureSkipVerify = true
	verified := false
	cfg.VerifyConnection = func(s tls.ConnectionState) error {
		if err := peer(s, serverPin, Server, c.Clock()); err != nil {
			return err
		}
		verified = true
		return nil
	}
	cfg.GetClientCertificate = func(*tls.CertificateRequestInfo) (*tls.Certificate, error) {
		// Go TLS 1.3 additionally verifies CertificateVerify and Finished BEFORE
		// invoking this callback. verified alone is not a possession-proof flag.
		if !verified {
			return nil, ErrHandshake
		}
		return cert, nil
	}
	return cfg, nil
}

// ServerHandshake admits only currently enrolled client keys, never unknown or
// pending bootstrap keys. See ClientHandshake for ownership and authority limits.
// ConnectionState peer certificate identifies only this transport, not a grant.
func ServerHandshake(ctx context.Context, raw net.Conn, c HandshakeConfig, lookup EnrollmentLookup) (*tls.Conn, error) {
	return handshake(ctx, raw, c, func(ctx context.Context) (*tls.Config, error) {
		cert, err := c.local(Server)
		if err != nil || lookup == nil {
			return nil, ErrHandshakeConfig
		}
		cfg := baseTLS(c)
		cfg.Certificates = []tls.Certificate{*cert}
		cfg.ClientAuth = tls.RequireAnyClientCert // exact validation below, no CA roots
		cfg.VerifyConnection = func(s tls.ConnectionState) error {
			if s.DidResume || len(s.PeerCertificates) != 1 {
				return ErrHandshake
			}
			pin, err := lookup(ctx, bytes.Clone(s.PeerCertificates[0].RawSubjectPublicKeyInfo))
			if err != nil || ctx.Err() != nil {
				return ErrHandshake
			}
			return peer(s, pin, Client, c.Clock())
		}
		return cfg, nil
	}, false)
}

func handshake(ctx context.Context, raw net.Conn, c HandshakeConfig, configure func(context.Context) (*tls.Config, error), client bool) (conn *tls.Conn, err error) {
	if raw == nil {
		return nil, ErrHandshakeConfig
	}
	ok := false
	defer func() {
		if !ok {
			_ = raw.Close()
		}
	}()
	if ctx == nil || c.Timeout <= 0 {
		return nil, ErrHandshakeConfig
	}
	ctx, cancel := context.WithTimeout(ctx, c.Timeout)
	defer cancel()
	deadline, _ := ctx.Deadline()
	if ctx.Err() != nil || raw.SetDeadline(deadline) != nil {
		return nil, ErrHandshake
	}
	cfg, e := configure(ctx)
	if e != nil {
		return nil, ErrHandshakeConfig
	}
	if client {
		conn = tls.Client(raw, cfg)
	} else {
		conn = tls.Server(raw, cfg)
	}
	if conn.HandshakeContext(ctx) != nil || ctx.Err() != nil {
		return nil, ErrHandshake
	}
	if raw.SetDeadline(time.Time{}) != nil {
		return nil, ErrHandshake
	}
	ok = true
	return conn, nil
}
