// Package authorization evaluates supplied policy snapshots only. It does not
// authenticate callers, validate UI consent, read stores, or execute operations.
package authorization

// Scope is a closed capability set. Clipboard and future capabilities are absent.
type Scope uint64

const (
	ScreenObservation Scope = 1 << iota
	ClickBackgroundInput
	Typing
	BringWindowsForward
	// ApprovedDesktop is the exact bundle disclosed by the approved Enable prompt.
	ApprovedDesktop = ScreenObservation | ClickBackgroundInput | Typing | BringWindowsForward
)

func known(s Scope) bool { return s & ^ApprovedDesktop == 0 }

// Binding identifies one client on one broker installation (this computer).
// Names/labels are not authenticated identities. Installation identity continuity
// and correct mapping to this computer must be established by the caller.
type Binding struct{ Client, Installation string }

func (b Binding) valid() bool { return b.Client != "" && b.Installation != "" }

// RecordState must be supplied by a trusted loader; zero, missing, corrupt,
// denied, unavailable and unknown records cannot authorize. No repair is done.
type RecordState uint8

const (
	Missing RecordState = iota
	Usable
	Denied
	Revoked
	Corrupt
	Unavailable
)

// Authority is the current durable enrollment/revocation snapshot. Enrollment
// and grant revocation generations are independent, nonzero equality fences.
// Revoking must durably advance the appropriate generation before acknowledging
// success. This evaluator neither persists increments nor prevents rollback.
type Authority struct {
	State                                 RecordState
	Binding                               Binding
	EnrollmentGeneration, GrantGeneration uint64
}

// Consent is a separately recorded, caller-validated application decision, not
// an arbitrary IPC approved flag or a consequence of enrollment/same-login trust.
type Consent struct {
	State                                 RecordState
	Binding                               Binding
	DecisionID                            string
	Scopes                                Scope
	EnrollmentGeneration, GrantGeneration uint64
}

// Grant is a committed durable authorization referencing the exact consent.
// It intentionally has no runtime/session expiry: it persists for this client
// on this installation until revoked, but is unusable without a current attachment.
type Grant struct {
	State                                 RecordState
	Binding                               Binding
	ConsentID                             string
	Scopes                                Scope
	EnrollmentGeneration, GrantGeneration uint64
}

// Runtime is the current broker context, supplied independently of attachment
// claims. Incarnation must change on restart; Session identifies the current OS
// interactive session. Neither is inferred from durable grants.
type Runtime struct{ Installation, Session, Incarnation string }

// Attachment is a caller-validated CURRENT authenticated attachment. Validated
// means the caller has checked authentication, active attachment membership,
// peer user/session, and binding to this runtime. Setting it is not authentication.
// This pure evaluator cannot detect a forged flag or an attachment detached since
// the snapshot. Fresh validation is required after reconnect/restart/session change.
type Attachment struct {
	Validated                             bool
	Binding                               Binding
	ID, Session, Incarnation              string
	EnrollmentGeneration, GrantGeneration uint64
}

type Readiness struct {
	SessionReady bool
	Available    Scope
}

type Input struct {
	Authority              Authority
	Consent                Consent
	Grant                  Grant
	Runtime                Runtime
	Attachment             Attachment
	Requested, LocalPolicy Scope
	OS                     Readiness
	// Supplied by the separate operation-approval authority, never by consent.
	// For operations not needing a prompt, that authority still decides eligibility.
	OperationApproved bool
}

type Decision struct{ Allowed Scope }

// Evaluate returns only the intersection of the exact approved bundle, request,
// local policy and OS availability. Unknown bits anywhere fail closed, rather
// than being silently masked. A partial intersection is NOT approval to execute
// a compound operation: the caller must require all of that operation's scopes.
// Inputs are values, with no mutation, fallback, recovery, or implicit consent.
func Evaluate(in Input) Decision {
	a, c, g, t, r := in.Authority, in.Consent, in.Grant, in.Attachment, in.Runtime
	deny := Decision{}
	if a.State != Usable || c.State != Usable || g.State != Usable || !a.Binding.valid() ||
		c.Binding != a.Binding || g.Binding != a.Binding || t.Binding != a.Binding {
		return deny
	}
	if a.EnrollmentGeneration == 0 || a.GrantGeneration == 0 ||
		c.EnrollmentGeneration != a.EnrollmentGeneration || g.EnrollmentGeneration != a.EnrollmentGeneration || t.EnrollmentGeneration != a.EnrollmentGeneration ||
		c.GrantGeneration != a.GrantGeneration || g.GrantGeneration != a.GrantGeneration || t.GrantGeneration != a.GrantGeneration {
		return deny
	}
	if c.DecisionID == "" || g.ConsentID != c.DecisionID || c.Scopes != ApprovedDesktop || g.Scopes != c.Scopes {
		return deny
	}
	if !t.Validated || t.ID == "" || r.Installation != a.Binding.Installation || r.Session == "" || r.Incarnation == "" ||
		t.Session != r.Session || t.Incarnation != r.Incarnation {
		return deny
	}
	if !known(in.Requested) || !known(in.LocalPolicy) || !known(in.OS.Available) || !in.OS.SessionReady || !in.OperationApproved {
		return deny
	}
	return Decision{Allowed: ApprovedDesktop & g.Scopes & in.Requested & in.LocalPolicy & in.OS.Available}
}
