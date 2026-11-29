package googleworkspace

import (
	"context"
	"errors"
	"fmt"
	"io"
	"strings"
	"time"

	"cercano/source/server/internal/secrets"
)

var errAccessSerialization = errors.New("Google Workspace access snapshots cannot be serialized")

// AccessSnapshot is immutable, memory-only metadata for one admitted attempt,
// not a reusable credential source or proof of remote execution/revocation.
// It contains only the access token, never refresh credentials or client secrets.
// Scopes are actual validated grants; ClientID is host OAuth exchange provenance,
// not a claim about an audience extracted from Google's access token.
// Do not put snapshots or their accessor results in logs, status, RPCs or storage.
// The zero value conveys no admission. Previously admitted work can outlive logout.
type AccessSnapshot struct {
	access, subject, email, clientID, revision string
	expiresAt                                  time.Time
	scopes                                     []string
}

func (a AccessSnapshot) AccessToken() string  { return a.access }
func (a AccessSnapshot) Subject() string      { return a.subject }
func (a AccessSnapshot) Email() string        { return a.email }
func (a AccessSnapshot) ClientID() string     { return a.clientID }
func (a AccessSnapshot) Revision() string     { return a.revision }
func (a AccessSnapshot) ExpiresAt() time.Time { return a.expiresAt }
func (a AccessSnapshot) Scopes() []string     { return append([]string(nil), a.scopes...) }

// Defensive formatting/encoding guards are not permission to log metadata.
// Formatter covers numeric and invalid verbs too: Stringer alone permits fmt
// to recursively expose the private fields for verbs such as %d and %f.
func (a AccessSnapshot) Format(s fmt.State, _ rune) {
	_, _ = io.WriteString(s, a.String())
}

func (AccessSnapshot) String() string               { return "[Google Workspace access snapshot redacted]" }
func (a AccessSnapshot) GoString() string           { return a.String() }
func (AccessSnapshot) MarshalJSON() ([]byte, error) { return nil, errAccessSerialization }
func (AccessSnapshot) MarshalText() ([]byte, error) { return nil, errAccessSerialization }
func (AccessSnapshot) GobEncode() ([]byte, error)   { return nil, errAccessSerialization }

func accessSnapshot(c credential, revision string) AccessSnapshot {
	return AccessSnapshot{access: c.Access, subject: c.Subject, email: c.Email,
		clientID: c.ClientID, revision: revision, expiresAt: c.ExpiresAt,
		scopes: append([]string(nil), c.Scopes...)}
}

// AdmitAccess returns metadata from the exact coordinated snapshot whose revision
// was admitted. It never composes Token and Status reads, retries a stale revision,
// or falls back to a legacy CRUD store. Each transmission attempt needs admission.
func (m *Manager) AdmitAccess(ctx context.Context) (AccessSnapshot, error) {
	if err := secrets.CheckAllowed(); err != nil {
		return AccessSnapshot{}, err
	}
	m.mu.Lock()
	defer m.mu.Unlock()
	if err := ctx.Err(); err != nil {
		return AccessSnapshot{}, err
	}
	if !secrets.IsCoordinated(m.store) {
		return AccessSnapshot{}, ErrCredential
	}
	return m.coordinatedAccess(ctx)
}

func (m *Manager) validateAdmission(ctx context.Context, c credential, revision string) error {
	if err := ctx.Err(); err != nil {
		return err
	}
	if err := secrets.CheckAllowed(); err != nil {
		return err
	}
	if strings.TrimSpace(c.Access) == "" || strings.TrimSpace(c.ClientID) == "" ||
		c.ClientID != m.config.ClientID || strings.TrimSpace(revision) == "" {
		return ErrCredential
	}
	if strings.TrimSpace(c.Subject) == "" || strings.TrimSpace(c.Email) == "" {
		return ErrIdentity
	}
	if !covers(c.Scopes, m.config.Scopes) {
		return ErrScopes
	}
	for _, scope := range c.Scopes {
		if scope == "" || strings.ContainsAny(scope, " \t\r\n") {
			return ErrScopes
		}
	}
	if c.ExpiresAt.IsZero() || !m.now().Before(c.ExpiresAt.Add(-30*time.Second)) {
		return ErrCredential
	}
	return nil
}
