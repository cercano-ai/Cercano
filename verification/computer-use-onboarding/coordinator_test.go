package onboardingfixture

import (
	"errors"
	"fmt"
	"strings"
	"testing"
)

type memory struct {
	credentials                         map[string]Handle
	enrollments                         map[string]Enrollment
	grants                              map[string]Grant
	credentialError                     error
	writes, failAt, prompts, provisions int
	approve                             bool
	decisions                           []Consent
	os                                  OSState
	seq                                 int
}

func fresh() *memory {
	return &memory{credentials: map[string]Handle{}, enrollments: map[string]Enrollment{}, grants: map[string]Grant{}, approve: true, os: OSState{Ready, allScopes}}
}
func (m *memory) write() error {
	m.writes++
	if m.writes == m.failAt {
		return errors.New("synthetic backend detail must not escape")
	}
	return nil
}

type credentials struct{ m *memory }

func (s credentials) Read(id string) (Handle, error) {
	if s.m.credentialError != nil {
		return Handle{}, s.m.credentialError
	}
	h, ok := s.m.credentials[id]
	if !ok {
		return h, ErrMissing
	}
	return h, nil
}
func (s credentials) Write(id string, h Handle) error {
	if err := s.m.write(); err != nil {
		return err
	}
	s.m.provisions++
	s.m.credentials[id] = h
	return nil
}

type registry struct{ m *memory }

func clone(e Enrollment) Enrollment {
	if e.Pending != nil {
		tx := *e.Pending
		e.Pending = &tx
	}
	return e
}
func (s registry) Read(id string) (Enrollment, error) {
	e, ok := s.m.enrollments[id]
	if !ok {
		return e, ErrMissing
	}
	return clone(e), nil
}
func (s registry) Write(id string, e Enrollment) error {
	if err := s.m.write(); err != nil {
		return err
	}
	s.m.enrollments[id] = clone(e)
	return nil
}

type ledger struct{ m *memory }

func (s ledger) Read(id string) (Grant, error) {
	g, ok := s.m.grants[id]
	if !ok {
		return g, ErrMissing
	}
	return g, nil
}
func (s ledger) Write(id string, g Grant) error {
	if err := s.m.write(); err != nil {
		return err
	}
	s.m.grants[id] = g
	return nil
}
func (m *memory) Decide(d Consent) (bool, error) {
	m.prompts++
	m.decisions = append(m.decisions, d)
	return m.approve, nil
}
func (m *memory) Probe(string) OSState { return m.os }
func (m *memory) Next() string         { m.seq++; return fmt.Sprint("synthetic-", m.seq) }
func broker(t *testing.T, m *memory, p Lifetime) *Coordinator {
	t.Helper()
	c, err := New(credentials{m}, registry{m}, ledger{m}, m, m, m, p)
	if err != nil {
		t.Fatal(err)
	}
	return c
}
func client(id string) Client { return Client{id, "desktop", Handle{"private-synthetic-" + id}} }
func attach(t *testing.T, c *Coordinator, cl Client) Attachment {
	t.Helper()
	a, err := c.Reconnect(cl)
	if err != nil {
		t.Fatal(err)
	}
	return a
}
func allowed(c *Coordinator, cl Client, a Attachment) Scope {
	return c.Status(cl, a, allScopes, allScopes).Allowed
}
func enable(t *testing.T, c *Coordinator, cl Client, s Scope) {
	t.Helper()
	if err := c.Enable(cl, s); err != nil {
		t.Fatal(err)
	}
}

func TestConsentAndReadiness(t *testing.T) {
	for _, yes := range []bool{true, false} {
		t.Run(fmt.Sprint(yes), func(t *testing.T) {
			m := fresh()
			m.approve = yes
			m.os = OSState{NeedsUserAction, 0}
			c := broker(t, m, RetainAcrossRestart)
			cl := client("a")
			err := c.Enable(cl, Observe|Input)
			if m.prompts != 1 || len(m.decisions) != 1 || m.decisions[0].Scope != Observe|Input {
				t.Fatal("not one exact-scope decision")
			}
			if !yes {
				if err != ErrDenied || m.provisions != 0 {
					t.Fatal("denial provisioned")
				}
				if _, err = c.Reconnect(cl); err == nil {
					t.Fatal("denial attached")
				}
				if c.Enable(cl, allScopes) == nil || m.prompts != 1 {
					t.Fatal("denial reset")
				}
				return
			}
			if err != nil {
				t.Fatal(err)
			}
			a := attach(t, c, cl)
			if s := c.Status(cl, a, allScopes, allScopes); s.OS != NeedsUserAction || s.Allowed != 0 {
				t.Fatal("OS readiness fabricated")
			}
			m.os = OSState{Unsupported, allScopes}
			if allowed(c, cl, a) != 0 {
				t.Fatal("unsupported OS allowed")
			}
			m.os = OSState{Ready, Observe}
			if allowed(c, cl, a) != Observe {
				t.Fatal("OS intersection")
			}
			m.os.Available = allScopes
			if allowed(c, cl, a) != Observe|Input || m.prompts != 1 {
				t.Fatal("capability expanded consent")
			}
			if c.Status(cl, a, allScopes, Observe).Allowed != Observe {
				t.Fatal("local policy ignored")
			}
		})
	}
}
func TestRestartLifetimeAndScope(t *testing.T) {
	for _, p := range []Lifetime{RuntimeOnly, RetainAcrossRestart} {
		t.Run(fmt.Sprint(p), func(t *testing.T) {
			m := fresh()
			cl := client("a")
			c := broker(t, m, p)
			enable(t, c, cl, Observe)
			old := attach(t, c, cl)
			if allowed(c, cl, old) != Observe {
				t.Fatal("initial grant")
			}
			c = broker(t, m, p)
			a := attach(t, c, cl)
			if a.ID == old.ID || a.Incarnation == old.Incarnation || a.Client != old.Client || m.prompts != 1 || m.provisions != 1 {
				t.Fatal("restart re-paired or reused attachment")
			}
			if allowed(c, cl, old) != 0 {
				t.Fatal("stale lease")
			}
			want := Scope(0)
			if p == RetainAcrossRestart {
				want = Observe
			}
			if allowed(c, cl, a) != want {
				t.Fatal("lifetime policy")
			}
			if c.Enable(cl, allScopes) == nil || m.prompts != 1 {
				t.Fatal("scope expanded on enable")
			}
			a = attach(t, c, cl)
			if allowed(c, cl, a) != want {
				t.Fatal("reconnect expanded")
			}
		})
	}
	m := fresh()
	if _, err := New(credentials{m}, registry{m}, ledger{m}, m, m, m, 0); err == nil {
		t.Fatal("implicit lifetime default")
	}
}
func TestCredentialOutcomes(t *testing.T) {
	for _, outcome := range []error{ErrMissing, ErrLocked, ErrDenied, ErrCorrupt, ErrUnavailable} {
		t.Run(outcome.Error(), func(t *testing.T) {
			m := fresh()
			c := broker(t, m, RetainAcrossRestart)
			cl := client("a")
			if outcome != ErrMissing {
				m.credentialError = outcome
			}
			err := c.Enable(cl, Observe)
			if outcome == ErrMissing {
				if err != nil || m.provisions != 1 {
					t.Fatal("absent first enable")
				}
				return
			}
			if err != outcome || m.provisions != 0 || m.prompts != 0 {
				t.Fatal("unavailable treated as absent")
			}
		})
	}
	for _, outcome := range []error{ErrMissing, ErrLocked, ErrDenied, ErrCorrupt, ErrUnavailable} {
		t.Run("paired-"+outcome.Error(), func(t *testing.T) {
			m := fresh()
			c := broker(t, m, RetainAcrossRestart)
			cl := client("a")
			enable(t, c, cl, Observe)
			a := attach(t, c, cl)
			m.credentialError = outcome
			if _, err := c.Reconnect(cl); err != outcome {
				t.Fatal("credential outcome collapsed")
			}
			if allowed(c, cl, a) != 0 || c.Recover(cl) == nil || c.Enable(cl, Observe) == nil || m.provisions != 1 || m.prompts != 1 {
				t.Fatal("reprovisioned or retained authority")
			}
		})
	}
}

// Five durable writes: pending, credential, enrollment, grant, completion.
// Failed writes also model a crash immediately before each commit. Rebuilding
// discards runtime state; recovery must use only the exact durable transaction.
func TestStagedCommitFailuresAndCrashRecovery(t *testing.T) {
	for fail := 1; fail <= 5; fail++ {
		t.Run(fmt.Sprint(fail), func(t *testing.T) {
			m := fresh()
			m.failAt = fail
			c := broker(t, m, RetainAcrossRestart)
			cl := client("a")
			if err := c.Enable(cl, Observe); err != ErrStore {
				t.Fatal("failure acknowledged success")
			}
			if _, err := c.Reconnect(cl); err == nil {
				t.Fatal("partial commit attached")
			}
			if allowed(c, cl, Attachment{}) != 0 {
				t.Fatal("partial commit authorized")
			}
			c = broker(t, m, RetainAcrossRestart)
			m.failAt = 0
			err := c.Recover(cl)
			if fail == 1 {
				if err == nil || m.provisions != 0 {
					t.Fatal("lost consent reconstructed")
				}
				return
			}
			if err != nil {
				t.Fatal(err)
			}
			a := attach(t, c, cl)
			if allowed(c, cl, a) != Observe || m.prompts != 1 || m.provisions != 1 {
				t.Fatal("recovery broadened, prompted or duplicated provisioning")
			}
			if c.Recover(cl) == nil {
				t.Fatal("completed transaction replayed")
			}
		})
	}
}
func TestRevocationBeatsPendingAndRestart(t *testing.T) {
	for _, enrollment := range []bool{false, true} {
		for _, pending := range []bool{false, true} {
			t.Run(fmt.Sprint(enrollment, pending), func(t *testing.T) {
				m := fresh()
				c := broker(t, m, RetainAcrossRestart)
				cl := client("a")
				var old Attachment
				if pending {
					m.failAt = 4
					if c.Enable(cl, Observe) != ErrStore {
						t.Fatal("expected staged failure")
					}
					m.failAt = 0
				} else {
					enable(t, c, cl, Observe)
					old = attach(t, c, cl)
				}
				if c.Revoke(cl, enrollment) != nil {
					t.Fatal("revoke")
				}
				c = broker(t, m, RetainAcrossRestart)
				if c.Recover(cl) == nil || c.Enable(cl, allScopes) == nil || allowed(c, cl, old) != 0 {
					t.Fatal("revocation resurrected")
				}
				a, err := c.Reconnect(cl)
				if enrollment && err == nil {
					t.Fatal("revoked enrollment attached")
				}
				if err == nil && allowed(c, cl, a) != 0 {
					t.Fatal("revoked grant allowed")
				}
				if m.prompts != 1 {
					t.Fatal("revocation prompt loop")
				}
			})
		}
	}
}
func TestEnrollmentAloneAndMissingLedger(t *testing.T) {
	m := fresh()
	c := broker(t, m, RetainAcrossRestart)
	cl := client("a")
	enable(t, c, cl, Observe)
	delete(m.grants, cl.ID)
	a := attach(t, c, cl)
	if allowed(c, cl, a) != 0 || c.Recover(cl) == nil {
		t.Fatal("enrollment reconstructed grant")
	}
}
func TestTwoClientIsolationAndRedaction(t *testing.T) {
	m := fresh()
	c := broker(t, m, RetainAcrossRestart)
	a, b := client("a"), client("b")
	enable(t, c, a, Observe)
	enable(t, c, b, Input)
	aa, bb := attach(t, c, a), attach(t, c, b)
	if allowed(c, a, aa) != Observe || allowed(c, b, bb) != Input || allowed(c, a, bb) != 0 || allowed(c, b, aa) != 0 {
		t.Fatal("grant substitution")
	}
	forged := b
	forged.Handle = a.Handle
	if _, err := c.Reconnect(forged); err == nil {
		t.Fatal("key reference substitution")
	}
	if s := c.Status(forged, bb, allScopes, allScopes); s != (Status{OS: Unsupported}) {
		t.Fatal("foreign status exposed")
	}
	if err := c.RemoteAuthority(); err != ErrUnsupported {
		t.Fatal("remote authority accepted")
	}
	if c.Revoke(a, false) != nil || allowed(c, b, bb) != Input {
		t.Fatal("cross-client revocation")
	}
	text := fmt.Sprintf("%v %+v %#v %v", a, a, a, c.Status(a, aa, allScopes, allScopes))
	if strings.Contains(text, a.Handle.value) {
		t.Fatal("synthetic credential leaked")
	}
	m = fresh()
	m.failAt = 2
	c = broker(t, m, RetainAcrossRestart)
	if err := c.Enable(a, Observe); err != ErrStore || strings.Contains(fmt.Sprint(err), "backend") {
		t.Fatal("backend error leaked")
	}
}

func TestRuntimePendingCannotSurviveRestart(t *testing.T) {
	m := fresh()
	m.failAt = 4
	cl := client("a")
	c := broker(t, m, RuntimeOnly)
	if c.Enable(cl, Observe) != ErrStore {
		t.Fatal("expected interrupted grant")
	}
	m.failAt = 0
	c = broker(t, m, RuntimeOnly)
	if c.Recover(cl) == nil || allowed(c, cl, Attachment{}) != 0 || m.prompts != 1 {
		t.Fatal("runtime consent revived")
	}
}
func TestRevocationLedgerFailureStillInvalidates(t *testing.T) {
	m := fresh()
	cl := client("a")
	c := broker(t, m, RetainAcrossRestart)
	enable(t, c, cl, Observe)
	old := attach(t, c, cl)
	m.failAt = m.writes + 2
	if c.Revoke(cl, false) != ErrStore {
		t.Fatal("failed revocation acknowledged")
	}
	c = broker(t, m, RetainAcrossRestart)
	a := attach(t, c, cl)
	if allowed(c, cl, a) != 0 || allowed(c, cl, old) != 0 || c.Recover(cl) == nil {
		t.Fatal("old generation revived")
	}
}
func TestUnknownCredentialErrorIsRedacted(t *testing.T) {
	m := fresh()
	cl := client("a")
	m.credentialError = errors.New(cl.Handle.value)
	c := broker(t, m, RetainAcrossRestart)
	if err := c.Enable(cl, Observe); err != ErrUnavailable || strings.Contains(fmt.Sprint(err), cl.Handle.value) {
		t.Fatal("adapter diagnostic escaped")
	}
}
