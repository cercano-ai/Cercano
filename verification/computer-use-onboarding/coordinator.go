package onboardingfixture

import "sync"

type Coordinator struct {
	mu          sync.Mutex
	credentials CredentialStore
	registry    EnrollmentRegistry
	ledger      GrantLedger
	consent     ConsentDecisionSource
	readiness   ReadinessProbe
	ids         IDSource
	lifetime    Lifetime
	incarnation string
	attachments map[string]Attachment
}

func New(c CredentialStore, r EnrollmentRegistry, g GrantLedger, d ConsentDecisionSource, p ReadinessProbe, ids IDSource, lifetime Lifetime) (*Coordinator, error) {
	if lifetime != RuntimeOnly && lifetime != RetainAcrossRestart {
		return nil, ErrBlocked
	}
	return &Coordinator{credentials: c, registry: r, ledger: g, consent: d, readiness: p, ids: ids, lifetime: lifetime, incarnation: ids.Next(), attachments: make(map[string]Attachment)}, nil
}
func same(a, b Client) bool { return a.ID == b.ID && a.Desktop == b.Desktop && a.Handle == b.Handle }
func valid(c Client) bool   { return c.ID != "" && c.Desktop != "" && c.Handle.value != "" }

// Never expose adapter diagnostics, which could accidentally contain credentials.
func credentialOutcome(err error) error {
	switch err {
	case nil, ErrMissing, ErrLocked, ErrDenied, ErrCorrupt, ErrUnavailable:
		return err
	default:
		return ErrUnavailable
	}
}

// Enable only provisions a genuinely absent identity. No implicit re-enable of denial/revocation.
func (c *Coordinator) Enable(client Client, scope Scope) error {
	c.mu.Lock()
	defer c.mu.Unlock()
	if !valid(client) || scope == 0 || scope & ^allScopes != 0 {
		return ErrBlocked
	}
	if _, err := c.registry.Read(client.ID); err != ErrMissing {
		return ErrBlocked
	}
	if _, err := c.credentials.Read(client.ID); err != ErrMissing {
		if err != nil {
			return credentialOutcome(err)
		}
		return ErrBlocked
	}
	tx := Transaction{ID: c.ids.Next(), Scope: scope, Generation: 1, Incarnation: c.incarnation}
	yes, err := c.consent.Decide(Consent{Transaction: tx.ID, Client: client.ID, Desktop: client.Desktop, Scope: scope})
	if err != nil {
		return ErrBlocked
	}
	e := Enrollment{Client: client, State: Absent, Generation: 1}
	if !yes {
		if err := c.registry.Write(client.ID, e); err != nil {
			return ErrStore
		}
		if err := c.ledger.Write(client.ID, Grant{State: Denied, Generation: 1}); err != nil {
			return ErrStore
		}
		return ErrDenied
	}
	e.Pending = &tx
	if err := c.registry.Write(client.ID, e); err != nil {
		return ErrStore
	}
	return c.recover(client)
}
func (c *Coordinator) Recover(client Client) error {
	c.mu.Lock()
	defer c.mu.Unlock()
	return c.recover(client)
}
func (c *Coordinator) recover(client Client) error {
	e, err := c.registry.Read(client.ID)
	if err != nil || !same(e.Client, client) || e.State == IdentityRevoked || e.Pending == nil {
		return ErrBlocked
	}
	tx := *e.Pending
	if tx.Generation != e.Generation {
		return ErrBlocked
	}
	// Runtime-only consent cannot be revived into a fresh runtime by recovery.
	if c.lifetime == RuntimeOnly && tx.Incarnation != c.incarnation {
		return ErrBlocked
	}
	g, err := c.ledger.Read(client.ID)
	if err != nil && err != ErrMissing {
		return ErrStore
	}
	if g.State == GrantRevoked || g.State == Denied || (err == nil && g.Generation > tx.Generation) {
		return ErrBlocked
	}
	h, err := c.credentials.Read(client.ID)
	if err == ErrMissing {
		// Only the durable, exact first-enable transaction may finish provisioning.
		if e.State != Absent {
			return ErrMissing
		}
		if c.credentials.Write(client.ID, client.Handle) != nil {
			return ErrStore
		}
	} else if err != nil {
		return credentialOutcome(err)
	} else if h != client.Handle {
		return ErrBlocked
	}
	e.State = Enrolled
	if c.registry.Write(client.ID, e) != nil {
		return ErrStore
	}
	g = Grant{State: Scoped, Scope: tx.Scope, Generation: tx.Generation, Transaction: tx.ID, Desktop: client.Desktop, Incarnation: tx.Incarnation}
	if c.ledger.Write(client.ID, g) != nil {
		return ErrStore
	}
	e.Pending = nil
	if c.registry.Write(client.ID, e) != nil {
		return ErrStore
	}
	return nil
}
func (c *Coordinator) Reconnect(client Client) (Attachment, error) {
	c.mu.Lock()
	defer c.mu.Unlock()
	e, err := c.registry.Read(client.ID)
	if err != nil || !same(e.Client, client) || e.State != Enrolled || e.Pending != nil {
		return Attachment{}, ErrBlocked
	}
	h, err := c.credentials.Read(client.ID)
	if err != nil {
		return Attachment{}, credentialOutcome(err)
	}
	if h != client.Handle {
		return Attachment{}, ErrBlocked
	}
	a := Attachment{Client: client.ID, Desktop: client.Desktop, Incarnation: c.incarnation, ID: c.ids.Next(), generation: e.Generation}
	c.attachments[a.ID] = a
	return a, nil
}

// Status exposes no keys, ledger records, or operation results. Caller/attachment
// binding is synthetic state validation only, not a cryptographic boundary.
func (c *Coordinator) Status(client Client, a Attachment, requested, policy Scope) Status {
	c.mu.Lock()
	defer c.mu.Unlock()
	s := Status{OS: Unsupported}
	e, err := c.registry.Read(client.ID)
	if err != nil || !same(e.Client, client) {
		return s
	}
	s.Identity = e.State
	g, err := c.ledger.Read(client.ID)
	if err != nil {
		return s
	}
	s.Grant = g.State
	os := c.readiness.Probe(client.Desktop)
	s.OS = os.State
	stored, ok := c.attachments[a.ID]
	if !ok || stored != a || a.Client != client.ID || a.Desktop != client.Desktop || a.Incarnation != c.incarnation || a.generation != e.Generation || e.State != Enrolled || e.Pending != nil || g.State != Scoped || g.Generation != e.Generation || g.Desktop != client.Desktop || os.State != Ready {
		return s
	}
	h, err := c.credentials.Read(client.ID)
	if err != nil || h != client.Handle {
		return s
	}
	if c.lifetime == RuntimeOnly && g.Incarnation != c.incarnation {
		return s
	}
	s.Allowed = requested & policy & g.Scope & os.Available & allScopes
	return s
}

// Revoke invalidates pending work and all attachments before touching the ledger.
// A failed write never acknowledges success; retry is required.
func (c *Coordinator) Revoke(client Client, enrollment bool) error {
	c.mu.Lock()
	defer c.mu.Unlock()
	e, err := c.registry.Read(client.ID)
	if err != nil || !same(e.Client, client) {
		return ErrBlocked
	}
	e.Generation++
	e.Pending = nil
	if enrollment {
		e.State = IdentityRevoked
	}
	if c.registry.Write(client.ID, e) != nil {
		return ErrStore
	}
	if c.ledger.Write(client.ID, Grant{State: GrantRevoked, Generation: e.Generation}) != nil {
		return ErrStore
	}
	return nil
}
func (*Coordinator) RemoteAuthority() error { return ErrUnsupported }
