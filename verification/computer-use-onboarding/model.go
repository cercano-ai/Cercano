// Package onboardingfixture is a serialized, state-only simulation, not authentication.
package onboardingfixture

import "errors"

type Scope uint8

const (
	Observe Scope = 1 << iota
	Input
	Foreground
	allScopes = Observe | Input | Foreground
)

type Identity uint8

const (
	Absent Identity = iota
	Enrolled
	IdentityRevoked
)

type Authorization uint8

const (
	NoGrant Authorization = iota
	Scoped
	Denied
	GrantRevoked
)

type Readiness uint8

const (
	Ready Readiness = iota
	NeedsUserAction
	Unsupported
)

type Lifetime uint8

const (
	// No zero/default policy is accepted.
	RuntimeOnly Lifetime = iota + 1
	RetainAcrossRestart
)

var (
	ErrMissing     = errors.New("credential missing")
	ErrLocked      = errors.New("credential locked")
	ErrDenied      = errors.New("credential denied")
	ErrCorrupt     = errors.New("credential corrupt")
	ErrUnavailable = errors.New("credential unavailable")
	ErrBlocked     = errors.New("state blocked")
	ErrStore       = errors.New("storage failed")
	ErrUnsupported = errors.New("remote authority unsupported")
)

// Handle is synthetic, not a key or possession proof. Formatting is always redacted.
type Handle struct{ value string }

func (Handle) String() string   { return "[synthetic handle redacted]" }
func (Handle) GoString() string { return "[synthetic handle redacted]" }

type Client struct {
	ID, Desktop string
	Handle      Handle
}
type Transaction struct {
	ID          string
	Scope       Scope
	Generation  uint64
	Incarnation string
}
type Enrollment struct {
	Client     Client
	State      Identity
	Generation uint64
	Pending    *Transaction
}
type Grant struct {
	State                             Authorization
	Scope                             Scope
	Generation                        uint64
	Transaction, Desktop, Incarnation string
}
type Consent struct {
	Transaction, Client, Desktop string
	Scope                        Scope
}
type OSState struct {
	State     Readiness
	Available Scope
}
type Attachment struct {
	Client, Desktop, Incarnation, ID string
	generation                       uint64
}
type Status struct {
	Identity Identity
	Grant    Authorization
	OS       Readiness
	Allowed  Scope
}
