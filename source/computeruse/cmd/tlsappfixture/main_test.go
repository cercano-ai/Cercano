package main

import (
	"bytes"
	"cercano/source/computeruse/localauth"
	"testing"
	"time"
)

// Offline profile/key checks only: no listener, handshake or native TLS.
func TestIndependentIdentityProfile(t *testing.T) {
	a, ap, e := identity()
	if e != nil {
		t.Fatal("identity")
	}
	b, bp, e := identity()
	if e != nil {
		t.Fatal("identity")
	}
	if bytes.Equal(ap, bp) || a.Signer == b.Signer {
		t.Fatal("independent keys required")
	}
	if localauth.ValidateCertificate(a.Certificate, a.LocalPin, localauth.Server, time.Now()) != nil {
		t.Fatal("server profile")
	}
	if localauth.ValidateCertificate(a.Certificate, b.LocalPin, localauth.Server, time.Now()) == nil {
		t.Fatal("wrong pin accepted")
	}
	if localauth.ValidateCertificate(a.Certificate, a.LocalPin, localauth.Client, time.Now()) == nil {
		t.Fatal("wrong role accepted")
	}
}
