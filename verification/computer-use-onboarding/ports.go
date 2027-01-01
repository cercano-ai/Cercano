package onboardingfixture

// All ports are injected memory fakes in this fixture. Implementations must return
// copies and serialize use; this is not a concurrent multi-writer store protocol.
type CredentialStore interface {
	Read(client string) (Handle, error)
	Write(client string, handle Handle) error
}
type EnrollmentRegistry interface {
	Read(client string) (Enrollment, error)
	Write(client string, record Enrollment) error
}
type GrantLedger interface {
	Read(client string) (Grant, error)
	Write(client string, grant Grant) error
}

// Decide is a trusted TEST ASSERTION, not validation of a UI or IPC claim.
type ConsentDecisionSource interface{ Decide(Consent) (bool, error) }
type ReadinessProbe interface{ Probe(desktop string) OSState }
type IDSource interface{ Next() string }
