// Package localauth implements certificate checks and pinned stream TLS
// authentication, not enrollment authority, desktop grants, issuance or renewal
// approval. Native protection and authorization remain composition obligations.
package localauth

import (
	"bytes"
	"crypto"
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/x509"
	"errors"
	"fmt"
	"time"
)

// ProfileP256SHA256 is the named initial technical profile. It awaits security
// and integration acceptance; it selects no production lifetime or renewal lead.
const ProfileP256SHA256 = "local-self-signed-p256-sha256-v1"

type Role uint8

const (
	Server Role = iota + 1
	Client
)

var (
	ErrTrust       = errors.New("localauth: invalid protected trust input")
	ErrCertificate = errors.New("localauth: invalid certificate")
	ErrTime        = errors.New("localauth: invalid or outside validity time")
	ErrRole        = errors.New("localauth: invalid role")
	ErrKey         = errors.New("localauth: existing public key mismatch")
	ErrLead        = errors.New("localauth: invalid renewal lead")
)

// TrustedSPKI is an exact DER pin supplied from independently caller-protected
// authoritative metadata, NEVER learned from the certificate being checked.
// Construction checks shape only and cannot establish provenance or enrollment.
// The zero value is invalid.
type TrustedSPKI struct{ der []byte }

func (TrustedSPKI) Format(s fmt.State, _ rune) { _, _ = s.Write([]byte("[redacted trusted SPKI]")) }

func NewTrustedSPKI(der []byte) (TrustedSPKI, error) {
	key, err := x509.ParsePKIXPublicKey(der)
	if err != nil || !p256(key) {
		return TrustedSPKI{}, ErrTrust
	}
	canonical, err := x509.MarshalPKIXPublicKey(key)
	if err != nil || !bytes.Equal(canonical, der) {
		return TrustedSPKI{}, ErrTrust
	}
	return TrustedSPKI{der: bytes.Clone(der)}, nil
}

func p256(key crypto.PublicKey) bool {
	k, ok := key.(*ecdsa.PublicKey)
	return ok && k != nil && k.Curve == elliptic.P256() && k.X != nil && k.Y != nil && k.Curve.IsOnCurve(k.X, k.Y)
}

func validTime(t time.Time) bool { return !t.IsZero() && t.Year() >= 1 && t.Year() <= 9999 }

// ValidateCertificate validates exactly one untrusted DER leaf under
// ProfileP256SHA256. It uses no system roots, names, stores or network. Success
// does not prove peer possession, current enrollment, session binding or grants.
// Inputs must not be concurrently mutated. now is an explicit trusted clock
// sample; clock integrity/rollback policy is outside this package.
func ValidateCertificate(der []byte, pin TrustedSPKI, role Role, now time.Time) error {
	_, err := validate(der, pin, role, now)
	return err
}

func validate(der []byte, pin TrustedSPKI, role Role, now time.Time) (*x509.Certificate, error) {
	eku := x509.ExtKeyUsageServerAuth
	switch role {
	case Server:
	case Client:
		eku = x509.ExtKeyUsageClientAuth
	default:
		return nil, ErrRole
	}
	if len(pin.der) == 0 {
		return nil, ErrTrust
	}
	if !validTime(now) {
		return nil, ErrTime
	}
	c, err := x509.ParseCertificate(der)
	if err != nil || !bytes.Equal(c.Raw, der) {
		return nil, ErrCertificate
	}
	if c.PublicKeyAlgorithm != x509.ECDSA || !p256(c.PublicKey) ||
		c.SignatureAlgorithm != x509.ECDSAWithSHA256 ||
		!bytes.Equal(c.RawSubjectPublicKeyInfo, pin.der) ||
		!bytes.Equal(c.RawIssuer, c.RawSubject) || c.IsCA ||
		c.KeyUsage != x509.KeyUsageDigitalSignature ||
		len(c.ExtKeyUsage) != 1 || c.ExtKeyUsage[0] != eku ||
		len(c.UnknownExtKeyUsage) != 0 || len(c.UnhandledCriticalExtensions) != 0 {
		return nil, ErrCertificate
	}
	// CheckSignatureFrom would impose CA semantics on this intentionally non-CA
	// self-signed leaf. Verify its signature directly using its pinned public key.
	if c.CheckSignature(x509.ECDSAWithSHA256, c.RawTBSCertificate, c.Signature) != nil {
		return nil, ErrCertificate
	}
	if !validTime(c.NotBefore) || !validTime(c.NotAfter) || !c.NotBefore.Before(c.NotAfter) || now.Before(c.NotBefore) || !now.Before(c.NotAfter) {
		return nil, ErrTime
	}
	return c, nil
}

type RenewalTiming uint8

const (
	RenewalInvalid RenewalTiming = iota
	RenewalNotDue
	RenewalDue
)

// AssessRenewal checks only same-key cryptographic consistency and timing. Pass
// the existing signer's public key, not a signer: no signing or possession proof
// occurs. lead must be positive and strictly less than the certificate lifetime.
// Due means now >= NotAfter-lead, while still strictly before expiry.
// Neither result approves renewal. The caller must establish current enrollment
// and atomically revalidate enrollment, identity/pin, key/revocation generations,
// validity and unchanged consent/grants at publication; stale active booleans
// are not authority. There is no issuance, scheduler or mutation here.
func AssessRenewal(der []byte, pin TrustedSPKI, role Role, now time.Time, existingPublicKey crypto.PublicKey, lead time.Duration) (RenewalTiming, error) {
	c, err := validate(der, pin, role, now)
	if err != nil {
		return RenewalInvalid, err
	}
	if !p256(existingPublicKey) {
		return RenewalInvalid, ErrKey
	}
	spki, err := x509.MarshalPKIXPublicKey(existingPublicKey)
	if err != nil || !bytes.Equal(spki, pin.der) {
		return RenewalInvalid, ErrKey
	}
	// Add avoids the saturation of Time.Sub on long explicit validity intervals.
	if lead <= 0 || !c.NotBefore.Add(lead).Before(c.NotAfter) {
		return RenewalInvalid, ErrLead
	}
	if now.Before(c.NotAfter.Add(-lead)) {
		return RenewalNotDue, nil
	}
	return RenewalDue, nil
}
