package localauth

import (
	"crypto"
	"crypto/ecdsa"
	"crypto/ed25519"
	"crypto/elliptic"
	"crypto/rand"
	"crypto/x509"
	"crypto/x509/pkix"
	"encoding/asn1"
	"fmt"
	"math/big"
	"testing"
	"time"
)

var start = time.Date(2026, 11, 28, 12, 0, 0, 0, time.UTC)

func key(t *testing.T, curve elliptic.Curve) *ecdsa.PrivateKey {
	t.Helper()
	k, e := ecdsa.GenerateKey(curve, rand.Reader)
	if e != nil {
		t.Fatal(e)
	}
	return k
}
func template(role Role) *x509.Certificate {
	eku := x509.ExtKeyUsageServerAuth
	if role == Client {
		eku = x509.ExtKeyUsageClientAuth
	}
	return &x509.Certificate{SerialNumber: big.NewInt(1), Subject: pkix.Name{CommonName: "sensitive-test-label"}, NotBefore: start, NotAfter: start.Add(time.Hour), KeyUsage: x509.KeyUsageDigitalSignature, ExtKeyUsage: []x509.ExtKeyUsage{eku}, BasicConstraintsValid: true, SignatureAlgorithm: x509.ECDSAWithSHA256}
}
func issue(t *testing.T, c, parent *x509.Certificate, pub crypto.PublicKey, signer crypto.Signer) []byte {
	t.Helper()
	der, e := x509.CreateCertificate(rand.Reader, c, parent, pub, signer)
	if e != nil {
		t.Fatal(e)
	}
	return der
}
func pinFor(t *testing.T, pub crypto.PublicKey) TrustedSPKI {
	t.Helper()
	der, e := x509.MarshalPKIXPublicKey(pub)
	if e != nil {
		t.Fatal(e)
	}
	p, e := NewTrustedSPKI(der)
	if e != nil {
		t.Fatal(e)
	}
	return p
}
func TestRolesAndBoundaries(t *testing.T) {
	k := key(t, elliptic.P256())
	p := pinFor(t, k.Public())
	for _, role := range []Role{Server, Client} {
		c := template(role)
		der := issue(t, c, c, k.Public(), k)
		for _, tc := range []struct {
			name string
			now  time.Time
			good bool
		}{
			{"before", start.Add(-time.Nanosecond), false}, {"start", start, true}, {"last", c.NotAfter.Add(-time.Nanosecond), true}, {"expiry", c.NotAfter, false}, {"after", c.NotAfter.Add(time.Nanosecond), false}, {"zero", time.Time{}, false}, {"invalid year", time.Date(10000, 1, 1, 0, 0, 0, 0, time.UTC), false},
		} {
			t.Run(fmt.Sprint(role)+tc.name, func(t *testing.T) {
				if e := ValidateCertificate(der, p, role, tc.now); (e == nil) != tc.good {
					t.Fatalf("unexpected result: %v", e)
				}
			})
		}
		if ValidateCertificate(der, p, Role(99), start) != ErrRole {
			t.Fatal("role")
		}
		if ValidateCertificate(der, TrustedSPKI{}, role, start) != ErrTrust {
			t.Fatal("zero trust")
		}
	}
}
func TestRejectedCertificates(t *testing.T) {
	k := key(t, elliptic.P256())
	other := key(t, elliptic.P256())
	p := pinFor(t, k.Public())
	cases := []struct {
		name   string
		change func(*x509.Certificate)
	}{
		{"wrong purpose", func(c *x509.Certificate) { c.ExtKeyUsage = []x509.ExtKeyUsage{x509.ExtKeyUsageClientAuth} }},
		{"both purposes", func(c *x509.Certificate) { c.ExtKeyUsage = append(c.ExtKeyUsage, x509.ExtKeyUsageClientAuth) }},
		{"no purpose", func(c *x509.Certificate) { c.ExtKeyUsage = nil }},
		{"any purpose", func(c *x509.Certificate) { c.ExtKeyUsage = []x509.ExtKeyUsage{x509.ExtKeyUsageAny} }},
		{"unknown purpose", func(c *x509.Certificate) { c.UnknownExtKeyUsage = []asn1.ObjectIdentifier{{1, 2, 3, 4}} }},
		{"CA", func(c *x509.Certificate) { c.IsCA = true }},
		{"extra usage", func(c *x509.Certificate) { c.KeyUsage |= x509.KeyUsageKeyEncipherment }},
		{"no usage", func(c *x509.Certificate) { c.KeyUsage = 0 }},
		{"critical", func(c *x509.Certificate) {
			c.ExtraExtensions = []pkix.Extension{{Id: asn1.ObjectIdentifier{1, 2, 3, 4}, Critical: true, Value: []byte{5, 0}}}
		}},
		{"algorithm", func(c *x509.Certificate) { c.SignatureAlgorithm = x509.ECDSAWithSHA384 }},
		{"empty interval", func(c *x509.Certificate) { c.NotAfter = c.NotBefore }},
		{"reversed interval", func(c *x509.Certificate) { c.NotAfter = c.NotBefore.Add(-time.Hour) }},
		{"zero start", func(c *x509.Certificate) { c.NotBefore = time.Time{} }},
		{"zero end", func(c *x509.Certificate) { c.NotAfter = time.Time{} }},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			c := template(Server)
			tc.change(c)
			der := issue(t, c, c, k.Public(), k)
			if ValidateCertificate(der, p, Server, start) == nil {
				t.Fatal("accepted")
			}
		})
	}
	c := template(Server)
	der := issue(t, c, c, k.Public(), k)
	for name, bad := range map[string][]byte{"nil": nil, "garbage": {1, 2, 3}, "truncated": der[:len(der)-1], "trailing": append(append([]byte{}, der...), 0), "concatenated": append(append([]byte{}, der...), der...)} {
		t.Run(name, func(t *testing.T) {
			if ValidateCertificate(bad, p, Server, start) == nil {
				t.Fatal("accepted")
			}
		})
	}
	damaged := append([]byte{}, der...)
	damaged[len(damaged)-1] ^= 1
	if ValidateCertificate(damaged, p, Server, start) == nil {
		t.Fatal("signature")
	}
	if ValidateCertificate(der, pinFor(t, other.Public()), Server, start) == nil {
		t.Fatal("pin")
	}
	wrongSignature := issue(t, c, c, k.Public(), other)
	if ValidateCertificate(wrongSignature, p, Server, start) == nil {
		t.Fatal("foreign signature")
	}
	parent := template(Server)
	parent.Subject.CommonName = "different issuer"
	if ValidateCertificate(issue(t, c, parent, k.Public(), k), p, Server, start) == nil {
		t.Fatal("not self-issued")
	}
	edPub, edKey, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		t.Fatal(err)
	}
	edSPKI, _ := x509.MarshalPKIXPublicKey(edPub)
	edCert := template(Server)
	edCert.SignatureAlgorithm = x509.PureEd25519
	if ValidateCertificate(issue(t, edCert, edCert, edPub, edKey), TrustedSPKI{der: edSPKI}, Server, start) == nil {
		t.Fatal("public key algorithm")
	}
	if _, err := NewTrustedSPKI(edSPKI); err != ErrTrust {
		t.Fatal("algorithm trust")
	}
	wide := key(t, elliptic.P384())
	wideDER, _ := x509.MarshalPKIXPublicKey(wide.Public())
	if _, e := NewTrustedSPKI(wideDER); e != ErrTrust {
		t.Fatal("curve trust")
	}
	if ValidateCertificate(issue(t, c, c, wide.Public(), wide), TrustedSPKI{der: wideDER}, Server, start) == nil {
		t.Fatal("curve")
	}
}
func TestRenewal(t *testing.T) {
	k := key(t, elliptic.P256())
	p := pinFor(t, k.Public())
	c := template(Client)
	der := issue(t, c, c, k.Public(), k)
	for _, tc := range []struct {
		name string
		now  time.Time
		lead time.Duration
		want RenewalTiming
	}{
		{"not due", start, 10 * time.Minute, RenewalNotDue},
		{"before due", start.Add(50*time.Minute - time.Nanosecond), 10 * time.Minute, RenewalNotDue},
		{"due", start.Add(50 * time.Minute), 10 * time.Minute, RenewalDue},
		{"last", c.NotAfter.Add(-time.Nanosecond), time.Nanosecond, RenewalDue},
		{"expired", c.NotAfter, 10 * time.Minute, RenewalInvalid},
		{"future", start.Add(-time.Nanosecond), 10 * time.Minute, RenewalInvalid},
		{"zero time", time.Time{}, 10 * time.Minute, RenewalInvalid},
		{"zero lead", start, 0, RenewalInvalid}, {"negative lead", start, -1, RenewalInvalid},
		{"whole lifetime", start, time.Hour, RenewalInvalid}, {"excess lead", start, time.Hour + 1, RenewalInvalid},
		{"just under lifetime", start, time.Hour - 1, RenewalNotDue},
	} {
		t.Run(tc.name, func(t *testing.T) {
			got, e := AssessRenewal(der, p, Client, tc.now, k.Public(), tc.lead)
			if got != tc.want || (e != nil) != (tc.want == RenewalInvalid) {
				t.Fatalf("got %v %v", got, e)
			}
		})
	}
	for _, pub := range []crypto.PublicKey{nil, (*ecdsa.PublicKey)(nil), &ecdsa.PublicKey{}, key(t, elliptic.P256()).Public(), key(t, elliptic.P384()).Public(), "not a key"} {
		if got, e := AssessRenewal(der, p, Client, start, pub, time.Minute); got != RenewalInvalid || e != ErrKey {
			t.Fatal("key accepted")
		}
	}
	// Assessment takes only a public key, so cannot invoke a signer's Sign method.
}
func TestRenewalExtremeIntervalsAndLeads(t *testing.T) {
	const maxLead = time.Duration(1<<63 - 1)
	const minLead = time.Duration(-1 << 63)
	k := key(t, elliptic.P256())
	p := pinFor(t, k.Public())
	for _, interval := range []struct {
		name       string
		begin, end time.Time
		long       bool
	}{
		{"over duration range", time.Date(1000, 1, 1, 0, 0, 0, 0, time.UTC), time.Date(2000, 1, 1, 0, 0, 0, 0, time.UTC), true},
		{"long near year 9999", time.Date(9000, 1, 1, 0, 0, 0, 0, time.UTC), time.Date(9999, 12, 31, 23, 59, 59, 0, time.UTC), true},
		{"short near year 9999", time.Date(9999, 12, 31, 22, 59, 59, 0, time.UTC), time.Date(9999, 12, 31, 23, 59, 59, 0, time.UTC), false},
	} {
		t.Run(interval.name, func(t *testing.T) {
			c := template(Client)
			c.NotBefore, c.NotAfter = interval.begin, interval.end
			der := issue(t, c, c, k.Public(), k)
			// Use Add, not Sub: these long lifetimes exceed the duration range,
			// so Sub would saturate and incorrectly reject the maximum lead.
			lead := maxLead
			if !interval.long {
				lead = 10 * time.Minute
			}
			due := c.NotAfter.Add(-lead)
			cases := []struct {
				name string
				now  time.Time
				lead time.Duration
				want RenewalTiming
				err  error
			}{
				{"start", c.NotBefore, lead, RenewalNotDue, nil},
				{"before due", due.Add(-time.Nanosecond), lead, RenewalNotDue, nil},
				{"exactly due", due, lead, RenewalDue, nil},
				{"after due", due.Add(time.Nanosecond), lead, RenewalDue, nil},
				{"last valid instant", c.NotAfter.Add(-time.Nanosecond), lead, RenewalDue, nil},
				{"exact expiry", c.NotAfter, lead, RenewalInvalid, ErrTime},
				{"before validity", c.NotBefore.Add(-time.Nanosecond), lead, RenewalInvalid, ErrTime},
				{"minimum negative lead", c.NotBefore, minLead, RenewalInvalid, ErrLead},
				{"zero lead", c.NotBefore, 0, RenewalInvalid, ErrLead},
				{"nanosecond before due", c.NotAfter.Add(-2 * time.Nanosecond), time.Nanosecond, RenewalNotDue, nil},
				{"nanosecond exactly due", c.NotAfter.Add(-time.Nanosecond), time.Nanosecond, RenewalDue, nil},
			}
			if !interval.long {
				cases = append(cases, struct {
					name string
					now  time.Time
					lead time.Duration
					want RenewalTiming
					err  error
				}{"maximum lead exceeds lifetime", c.NotBefore, maxLead, RenewalInvalid, ErrLead})
			}
			for _, tc := range cases {
				t.Run(tc.name, func(t *testing.T) {
					got, err := AssessRenewal(der, p, Client, tc.now, k.Public(), tc.lead)
					if got != tc.want || err != tc.err {
						t.Fatalf("got (%v, %v), want (%v, %v)", got, err, tc.want, tc.err)
					}
				})
			}
		})
	}
}

func TestTrustAndDiagnostics(t *testing.T) {
	k := key(t, elliptic.P256())
	raw, _ := x509.MarshalPKIXPublicKey(k.Public())
	p, e := NewTrustedSPKI(raw)
	if e != nil {
		t.Fatal(e)
	}
	raw[0] ^= 1
	c := template(Server)
	der := issue(t, c, c, k.Public(), k)
	if ValidateCertificate(der, p, Server, start) != nil {
		t.Fatal("trust aliases input")
	}
	for _, bad := range [][]byte{nil, raw, append(append([]byte{}, p.der...), 0)} {
		if _, e := NewTrustedSPKI(bad); e != ErrTrust {
			t.Fatal("bad trust")
		}
	}
	for _, verb := range []string{"%v", "%+v", "%#v", "%s", "%x"} {
		if fmt.Sprintf(verb, p) != "[redacted trusted SPKI]" {
			t.Fatal("pin leaked")
		}
	}
	if e := ValidateCertificate([]byte("sensitive-test-label"), p, Server, start); e != ErrCertificate || e.Error() != "localauth: invalid certificate" {
		t.Fatal("nonstatic diagnostic")
	}
}
