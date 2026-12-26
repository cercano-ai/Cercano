package localauth

import (
	"bytes"
	"context"
	"crypto/tls"
	"fmt"
	"net"
	"syscall"

	grpccredentials "google.golang.org/grpc/credentials"
)

// NativePreflight must establish native endpoint protection and peer provenance
// on this exact stream before any TLS traffic. Trusted composition must inject a
// real platform checker; there is deliberately no default. It must honor ctx,
// be bounded, and neither retain, close nor replace the stream. Its dependencies
// must be concurrency safe. A successful fake checker is NOT native proof.
type NativePreflight func(context.Context, net.Conn) error

// TransportIdentity is fresh handshake evidence only: not desktop permission,
// broker attachment, or application dispatch authority. The SPKI is not an
// enrollment source. Separate current application authorization remains required.
// Certificate subjects, resolver names and RPC metadata are not identity inputs.
type TransportIdentity struct {
	grpccredentials.CommonAuthInfo
	peerSPKI []byte
	role     Role
	binding  TransportBinding
}

// TransportBinding is a comparable, opaque per-handshake handle. Its zero value
// is invalid. Copies preserve identity; fresh transports never share a handle.
// It is not permission, a durable key, or a transport-liveness assertion.
type TransportBinding struct{ marker *transportMarker }

// Nonzero size prevents Go from coalescing pointers to zero-sized allocations.
type transportMarker struct{ nonzero byte }

func (TransportBinding) Format(s fmt.State, _ rune) {
	_, _ = s.Write([]byte("[redacted transport binding]"))
}
func (TransportIdentity) Format(s fmt.State, _ rune) {
	_, _ = s.Write([]byte("[redacted transport identity]"))
}

// ServerBinding succeeds only for evidence minted after a successful server-side
// handshake authenticating a client. Client-side evidence cannot authorize RPCs.
func (i TransportIdentity) ServerBinding() (TransportBinding, bool) {
	if i.role != Server || i.binding.marker == nil || len(i.peerSPKI) == 0 {
		return TransportBinding{}, false
	}
	return i.binding, true
}

func (TransportIdentity) AuthType() string { return "localauth" }

// PeerSPKI returns an independent copy of the authenticated transport peer key.
func (i TransportIdentity) PeerSPKI() []byte { return bytes.Clone(i.peerSPKI) }

type transportCredentials struct {
	role      Role
	config    HandshakeConfig
	serverPin TrustedSPKI
	lookup    EnrollmentLookup
	preflight NativePreflight
}

var _ grpccredentials.TransportCredentials = (*transportCredentials)(nil)

// NewClientCredentials snapshots byte configuration. Signer, clock and callbacks
// cannot be cloned: they remain shared trusted dependencies and must be bounded,
// concurrency safe and not mutated. Every connection revalidates the certificate.
func NewClientCredentials(c HandshakeConfig, serverPin TrustedSPKI, check NativePreflight) (grpccredentials.TransportCredentials, error) {
	if check == nil || len(serverPin.der) == 0 {
		return nil, ErrHandshakeConfig
	}
	if _, err := c.local(Client); err != nil {
		return nil, ErrHandshakeConfig
	}
	return (&transportCredentials{role: Client, config: c, serverPin: serverPin, preflight: check}).Clone(), nil
}

// NewServerCredentials requires both native preflight and current enrollment.
// It creates no listener, store, key, registry or application authority.
func NewServerCredentials(c HandshakeConfig, lookup EnrollmentLookup, check NativePreflight) (grpccredentials.TransportCredentials, error) {
	if check == nil || lookup == nil {
		return nil, ErrHandshakeConfig
	}
	if _, err := c.local(Server); err != nil {
		return nil, ErrHandshakeConfig
	}
	return (&transportCredentials{role: Server, config: c, lookup: lookup, preflight: check}).Clone(), nil
}

func (c *transportCredentials) Info() grpccredentials.ProtocolInfo {
	return grpccredentials.ProtocolInfo{SecurityProtocol: "tls", SecurityVersion: "1.3"}
}

func (c *transportCredentials) Clone() grpccredentials.TransportCredentials {
	clone := *c
	clone.config.Certificate = bytes.Clone(c.config.Certificate)
	clone.config.LocalPin.der = bytes.Clone(c.config.LocalPin.der)
	clone.serverPin.der = bytes.Clone(c.serverPin.der)
	return &clone
}

// OverrideServerName always rejects, including empty names, without mutation.
func (*transportCredentials) OverrideServerName(string) error { return ErrHandshakeConfig }

// ClientHandshake deliberately does not use gRPC's authority as a TLS server
// name: this native-stream protocol authenticates only the protected exact pin,
// never DNS, SNI, resolver metadata or certificate names. HTTP authority conveys
// no trust or application authorization here.
func (c *transportCredentials) ClientHandshake(ctx context.Context, _ string, raw net.Conn) (net.Conn, grpccredentials.AuthInfo, error) {
	return c.handshake(ctx, raw, Client)
}

// ServerHandshake has no caller context in gRPC; the existing configured timeout
// bounds the combined preflight and TLS work using a background parent.
func (c *transportCredentials) ServerHandshake(raw net.Conn) (net.Conn, grpccredentials.AuthInfo, error) {
	return c.handshake(context.Background(), raw, Server)
}

// Ownership is taken on entry, even on configuration/preflight failure. Failure
// closes raw and returns no connection or identity; success transfers ownership
// to the returned TLS connection, whose Close closes raw. No partial admission.
func (c *transportCredentials) handshake(ctx context.Context, raw net.Conn, role Role) (net.Conn, grpccredentials.AuthInfo, error) {
	if raw == nil {
		return nil, nil, ErrHandshakeConfig
	}
	ok := false
	defer func() {
		if !ok {
			_ = raw.Close()
		}
	}()
	if ctx == nil || c.role != role || c.preflight == nil || c.config.Timeout <= 0 {
		return nil, nil, ErrHandshakeConfig
	}
	ctx, cancel := context.WithTimeout(ctx, c.config.Timeout)
	defer cancel()
	deadline, _ := ctx.Deadline()
	if ctx.Err() != nil || raw.SetDeadline(deadline) != nil {
		return nil, nil, ErrHandshake
	}
	if c.preflight(ctx, raw) != nil || ctx.Err() != nil {
		return nil, nil, ErrHandshake
	}
	var conn *tls.Conn
	var err error
	if role == Client {
		conn, err = ClientHandshake(ctx, raw, c.config, c.serverPin)
	} else {
		conn, err = ServerHandshake(ctx, raw, c.config, c.lookup)
	}
	if err != nil {
		return nil, nil, err
	}
	state := conn.ConnectionState()
	info := TransportIdentity{CommonAuthInfo: grpccredentials.CommonAuthInfo{SecurityLevel: grpccredentials.PrivacyAndIntegrity}, peerSPKI: bytes.Clone(state.PeerCertificates[0].RawSubjectPublicKeyInfo), role: role, binding: TransportBinding{marker: &transportMarker{nonzero: 1}}}
	ok = true
	if rawSyscall, supportsSyscall := raw.(syscall.Conn); supportsSyscall {
		return &transportSyscallConn{Conn: conn, raw: rawSyscall}, info, nil
	}
	return conn, info, nil
}

// Keep all stream operations (including Close) on TLS; only descriptor access
// delegates to raw, matching gRPC's TLS credentials without an internal import.
// This wrapper is used only when raw actually implements syscall.Conn.
type transportSyscallConn struct {
	net.Conn
	raw syscall.Conn
}

func (c *transportSyscallConn) SyscallConn() (syscall.RawConn, error) {
	return c.raw.SyscallConn()
}
