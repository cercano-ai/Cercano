// Package googleworkspace owns Google OAuth credentials for Cercano. It does not
// configure or authenticate an MCP server. Coordinated stores fence operations
// across managers and processes; legacy CRUD stores require one Manager.
package googleworkspace

import (
	"context"
	"encoding/json"
	"errors"
	"io"
	"io/fs"
	"net/http"
	"net/url"
	"strings"
	"sync"
	"time"

	"cercano/source/server/internal/secrets"
)

const authorizeURL = "https://accounts.google.com/o/oauth2/v2/auth"
const tokenURL = "https://oauth2.googleapis.com/token"
const identityURL = "https://openidconnect.googleapis.com/v1/userinfo"
const revokeURL = "https://oauth2.googleapis.com/revoke"

var (
	ErrIdentity         = errors.New("Google Workspace validated identity required; sign in again")
	ErrIdentityMismatch = errors.New("Google Workspace account changed during refresh; sign in again")
	ErrLoginRequired    = errors.New("Google Workspace sign-in required")
	ErrScopes           = errors.New("Google Workspace required scopes not granted")
	ErrCredential       = errors.New("Google Workspace credential unavailable or malformed")
	ErrOAuth            = errors.New("Google Workspace OAuth request failed")
	ErrRevocation       = errors.New("Google Workspace remote revocation unconfirmed; revoke access in Google account settings")
)

// Config requires a registered Google Desktop OAuth client and an explicit full
// supported-feature scope set. No administrator scopes or client ID are defaulted.
// A desktop client secret is public application metadata, not a confidentiality
// boundary. Client is injectable for offline transport tests; redirects are never followed.
type Config struct {
	ClientID     string
	ClientSecret string
	Scopes       []string
	Client       *http.Client
	Options      secrets.Options
}

type credential struct {
	Subject   string    `json:"subject"`
	Email     string    `json:"verified_email"`
	ClientID  string    `json:"client_id"`
	Access    string    `json:"access"`
	Refresh   string    `json:"refresh"`
	ExpiresAt time.Time `json:"expires_at"`
	Scopes    []string  `json:"scopes"`
}

// Manager stores only in the supplied secrets abstraction, under a namespaced
// connection key. It never exposes refresh tokens, including in errors/status.
type Manager struct {
	mu     sync.Mutex
	store  secrets.Store
	key    string
	config Config
	now    func() time.Time
}

func NewManager(store secrets.Store, connection string, config Config) (*Manager, error) {
	if store == nil || strings.TrimSpace(connection) == "" || strings.TrimSpace(config.ClientID) == "" || len(config.Scopes) == 0 {
		return nil, errors.New("Google Workspace requires store, connection, registered client ID and supported scopes")
	}
	if secrets.IsCoordinated(store) {
		if _, ok := store.(secrets.RequestCredentials); !ok {
			return nil, ErrCredential
		}
		if _, ok := store.(secrets.SnapshotRefresher); !ok {
			return nil, ErrCredential
		}
		if _, ok := store.(secrets.RevisionDeleter); !ok {
			return nil, ErrCredential
		}
	}
	seen := map[string]bool{}
	for _, s := range config.Scopes {
		if s == "" || strings.ContainsAny(s, " \t\r\n") || seen[s] {
			return nil, errors.New("Google Workspace scopes must be nonempty unique OAuth scope values")
		}
		seen[s] = true
	}
	config.Scopes = append([]string(nil), config.Scopes...)
	client := http.Client{Timeout: 30 * time.Second}
	if config.Client != nil {
		client = *config.Client
	}
	if client.Timeout <= 0 {
		client.Timeout = 30 * time.Second
	}
	client.CheckRedirect = func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }
	config.Client = &client
	return &Manager{store: store, key: "google-workspace:" + connection, config: config, now: time.Now}, nil
}

func (m *Manager) mutation() error {
	if err := m.config.Options.CheckMutation(); err != nil {
		return err
	}
	return secrets.CheckMutation(m.store)
}
func covers(granted, required []string) bool {
	set := map[string]bool{}
	for _, s := range granted {
		set[s] = true
	}
	for _, s := range required {
		if !set[s] {
			return false
		}
	}
	return true
}
func (m *Manager) load() (credential, error) {
	raw, err := m.store.Get(m.key)
	if errors.Is(err, fs.ErrNotExist) || (err == nil && raw == "") {
		return credential{}, ErrLoginRequired
	}
	if err != nil {
		return credential{}, ErrCredential
	}
	return m.decode(raw)
}
func (m *Manager) decode(raw string) (credential, error) {
	var c credential
	if json.Unmarshal([]byte(raw), &c) != nil || c.ClientID != m.config.ClientID || c.Access == "" || c.Refresh == "" || c.ExpiresAt.IsZero() {
		return credential{}, ErrCredential
	}
	if c.Subject == "" || c.Email == "" {
		return credential{}, ErrIdentity
	}
	if !covers(c.Scopes, m.config.Scopes) {
		return credential{}, ErrScopes
	}
	return c, nil
}
func (m *Manager) save(c credential) error {
	if err := m.mutation(); err != nil {
		return err
	}
	b, _ := json.Marshal(c)
	if m.store.Set(m.key, string(b)) != nil {
		return ErrCredential
	}
	return nil
}

// Status is local credential state, not proof Google still accepts the grant.
// It deliberately contains neither credentials nor an inferred account identity.
type Status struct {
	Subject      string
	Email        string
	Connected    bool
	NeedsRefresh bool
	Scopes       []string
}

func (m *Manager) Status() (Status, error) {
	if err := secrets.CheckAllowed(); err != nil {
		return Status{}, err
	}
	m.mu.Lock()
	defer m.mu.Unlock()
	c, err := m.load()
	if errors.Is(err, ErrLoginRequired) {
		return Status{}, nil
	}
	if err != nil {
		return Status{}, err
	}
	return Status{Subject: c.Subject, Email: c.Email, Connected: true, NeedsRefresh: !m.now().Before(c.ExpiresAt.Add(-30 * time.Second)), Scopes: append([]string(nil), c.Scopes...)}, nil
}

// Token returns only a short-lived access token. Persist-before-return ensures
// refresh rotations survive restarts. This is not an MCP transport integration.
func (m *Manager) Token(ctx context.Context) (string, error) {
	if err := secrets.CheckAllowed(); err != nil {
		return "", err
	}
	m.mu.Lock()
	defer m.mu.Unlock()
	if err := ctx.Err(); err != nil {
		return "", err
	}
	if secrets.IsCoordinated(m.store) {
		access, err := m.coordinatedAccess(ctx)
		return access.AccessToken(), err
	}
	c, err := m.load()
	if err != nil {
		return "", err
	}
	if m.now().Before(c.ExpiresAt.Add(-30 * time.Second)) {
		return c.Access, nil
	}
	if err = m.mutation(); err != nil {
		return "", err
	}
	next, err := m.grant(ctx, url.Values{"grant_type": {"refresh_token"}, "refresh_token": {c.Refresh}}, c.Scopes)
	if err != nil {
		return "", err
	}
	if next.Subject != c.Subject {
		return "", ErrIdentityMismatch
	}
	if next.Refresh == "" {
		next.Refresh = c.Refresh
	}
	if err = ctx.Err(); err != nil {
		return "", err
	}
	if err = m.save(next); err != nil {
		return "", err
	}
	return next.Access, nil
}

func (m *Manager) post(ctx context.Context, endpoint string, form url.Values) (*http.Response, error) {
	req, err := http.NewRequestWithContext(ctx, http.MethodPost, endpoint, strings.NewReader(form.Encode()))
	if err != nil {
		return nil, ErrOAuth
	}
	req.Header.Set("Content-Type", "application/x-www-form-urlencoded")
	resp, err := m.config.Client.Do(req)
	if err != nil {
		return nil, ErrOAuth
	}
	return resp, nil
}
func (m *Manager) grant(ctx context.Context, form url.Values, inherited []string) (result credential, grantErr error) {
	form.Set("client_id", m.config.ClientID)
	if m.config.ClientSecret != "" {
		form.Set("client_secret", m.config.ClientSecret)
	}
	// expires_in must not be extended by token transport or identity validation.
	// Request start is a conservative origin, before Google can issue the token.
	started := m.now()
	resp, err := m.post(ctx, tokenURL, form)
	if err != nil {
		return credential{}, err
	}
	defer resp.Body.Close()
	var tr struct {
		Access  string  `json:"access_token"`
		Refresh string  `json:"refresh_token"`
		Type    string  `json:"token_type"`
		Expires int64   `json:"expires_in"`
		Scope   *string `json:"scope"`
		Error   string  `json:"error"`
	}
	if json.NewDecoder(io.LimitReader(resp.Body, 64<<10)).Decode(&tr) != nil {
		return credential{}, ErrOAuth
	}
	if resp.StatusCode != http.StatusOK {
		if tr.Error == "invalid_grant" {
			return credential{}, ErrLoginRequired
		}
		return credential{}, ErrOAuth
	}
	// Best-effort cleanup of an unusable newly issued browser grant. Never
	// revoke an existing refresh grant merely because refresh validation failed.
	defer func() {
		if grantErr != nil && form.Get("grant_type") == "authorization_code" {
			token := tr.Refresh
			if token == "" {
				token = tr.Access
			}
			if token != "" {
				cleanup, cancel := context.WithTimeout(context.Background(), 5*time.Second)
				defer cancel()
				if m.revoke(cleanup, token) != nil {
					grantErr = errors.Join(grantErr, ErrRevocation)
				}
			}
		}
	}()
	if tr.Access == "" || !strings.EqualFold(tr.Type, "Bearer") || tr.Expires <= 30 || tr.Expires > 86400 {
		return credential{}, ErrOAuth
	}
	scopes := inherited
	if tr.Scope != nil {
		scopes = strings.Fields(*tr.Scope)
	}
	if !covers(scopes, m.config.Scopes) {
		return credential{}, ErrScopes
	}
	subject, email, err := m.identity(ctx, tr.Access)
	if err != nil {
		return credential{}, err
	}
	expiresAt := started.Add(time.Duration(tr.Expires) * time.Second)
	// Apply the same safety window as Token/Status after validation has finished.
	if !m.now().Before(expiresAt.Add(-30 * time.Second)) {
		return credential{}, ErrOAuth
	}
	return credential{Subject: subject, Email: email, ClientID: m.config.ClientID, Access: tr.Access, Refresh: tr.Refresh, ExpiresAt: expiresAt, Scopes: append([]string(nil), scopes...)}, nil
}

// Disconnect always attempts local deletion even if remote revocation fails.
// Returned ErrRevocation means local deletion alone cannot remove Google's grant.
// On failure the user must revoke via Google account settings; no token is kept
// in an auxiliary retry file. Delete failures are reported, never hidden.
func (m *Manager) Disconnect(ctx context.Context) error {
	m.mu.Lock()
	defer m.mu.Unlock()
	if err := m.mutation(); err != nil {
		return err
	}
	if err := ctx.Err(); err != nil {
		return err
	}
	if secrets.IsCoordinated(m.store) {
		return m.coordinatedDisconnect(ctx)
	}
	raw, readErr := m.store.Get(m.key)
	if errors.Is(readErr, fs.ErrNotExist) {
		return nil
	}
	var remote error
	if readErr == nil && raw != "" {
		var c credential
		if json.Unmarshal([]byte(raw), &c) != nil {
			remote = ErrRevocation
		} else {
			token := c.Refresh
			if token == "" {
				token = c.Access
			}
			if token == "" || m.revoke(ctx, token) != nil {
				remote = ErrRevocation
			}
		}
	} else if readErr != nil && !errors.Is(readErr, fs.ErrNotExist) {
		remote = ErrRevocation
	}
	if err := m.store.Delete(m.key); err != nil && !errors.Is(err, fs.ErrNotExist) {
		return errors.Join(remote, ErrCredential)
	}
	return remote
}
func (m *Manager) revoke(ctx context.Context, token string) error {
	resp, err := m.post(ctx, revokeURL, url.Values{"token": {token}})
	if err != nil {
		return ErrRevocation
	}
	defer resp.Body.Close()
	if resp.StatusCode != http.StatusOK {
		return ErrRevocation
	}
	return nil
}

// saveAt publishes only against the revision captured before browser consent.
func (m *Manager) saveAt(ctx context.Context, c credential, revision string) error {
	if err := ctx.Err(); err != nil {
		return err
	}
	if err := m.mutation(); err != nil {
		return err
	}
	if !secrets.IsCoordinated(m.store) {
		return m.save(c)
	}
	b, _ := json.Marshal(c)
	return m.store.(secrets.Coordinated).SetAtRevision(ctx, m.key, revision, string(b))
}
func (m *Manager) coordinatedAccess(ctx context.Context) (AccessSnapshot, error) {
	requests := m.store.(secrets.RequestCredentials)
	snapshot, err := requests.CredentialSnapshot(ctx, m.key)
	if errors.Is(err, fs.ErrNotExist) {
		return AccessSnapshot{}, ErrLoginRequired
	}
	if err != nil {
		return AccessSnapshot{}, err
	}
	c, err := m.decode(snapshot.Payload)
	if err != nil {
		return AccessSnapshot{}, err
	}
	if !m.now().Before(c.ExpiresAt.Add(-30 * time.Second)) {
		if err = m.mutation(); err != nil {
			return AccessSnapshot{}, err
		}
		snapshot, err = m.store.(secrets.SnapshotRefresher).RefreshSnapshot(ctx, m.key, snapshot.Revision, func(refreshCtx context.Context, raw string) (string, error) {
			current, err := m.decode(raw)
			if err != nil {
				return "", err
			}
			next, err := m.grant(refreshCtx, url.Values{"grant_type": {"refresh_token"}, "refresh_token": {current.Refresh}}, current.Scopes)
			if err != nil {
				return "", err
			}
			if next.Subject != current.Subject {
				return "", ErrIdentityMismatch
			}
			if next.Refresh == "" {
				next.Refresh = current.Refresh
			}
			if err = m.mutation(); err != nil {
				return "", err
			}
			b, _ := json.Marshal(next)
			return string(b), nil
		})
		if err != nil {
			return AccessSnapshot{}, err
		}
		c, err = m.decode(snapshot.Payload)
		if err != nil {
			return AccessSnapshot{}, err
		}
	}
	if err = m.validateAdmission(ctx, c, snapshot.Revision); err != nil {
		return AccessSnapshot{}, err
	}
	if err = requests.AdmitAttempt(ctx, m.key, snapshot.Revision); err != nil {
		return AccessSnapshot{}, err
	}
	// Admission may block. Never export credentials whose safe lifetime was
	// consumed while waiting, even if the revision was successfully admitted.
	if err = m.validateAdmission(ctx, c, snapshot.Revision); err != nil {
		return AccessSnapshot{}, err
	}
	return accessSnapshot(c, snapshot.Revision), nil
}

// Local deletion linearizes before remote revocation. A stale observer must not
// delete or revoke a newly connected account. A returned token from an earlier
// admitted attempt may still be usable remotely after local logout.
func (m *Manager) coordinatedDisconnect(ctx context.Context) error {
	snapshot, err := m.store.(secrets.RequestCredentials).CredentialSnapshot(ctx, m.key)
	if errors.Is(err, fs.ErrNotExist) {
		// Google tombstones carry the observed revision even without a payload.
		// Advance it conditionally: consent begun before logout cannot publish,
		// and a concurrent reconnect must not be deleted or revoked.
		if snapshot.Revision != "" {
			return m.store.(secrets.RevisionDeleter).DeleteAtRevision(ctx, m.key, snapshot.Revision)
		}
		return nil
	}
	if err != nil {
		return err
	}
	if err = m.store.(secrets.RevisionDeleter).DeleteAtRevision(ctx, m.key, snapshot.Revision); err != nil {
		return err
	}
	var c credential
	if json.Unmarshal([]byte(snapshot.Payload), &c) != nil {
		return ErrRevocation
	}
	token := c.Refresh
	if token == "" {
		token = c.Access
	}
	if token == "" || m.revoke(ctx, token) != nil {
		return ErrRevocation
	}
	return nil
}

// identity accepts only Google's authenticated fixed HTTPS userinfo response.
// No caller email, token claims decoded without verification, or configurable
// issuer/URL is an identity authority. Redirects are disabled by NewManager.
func (m *Manager) identity(ctx context.Context, access string) (string, string, error) {
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, identityURL, nil)
	if err != nil {
		return "", "", ErrIdentity
	}
	req.Header.Set("Authorization", "Bearer "+access)
	resp, err := m.config.Client.Do(req)
	if err != nil {
		return "", "", ErrIdentity
	}
	defer resp.Body.Close()
	var v struct {
		Subject  string `json:"sub"`
		Email    string `json:"email"`
		Verified bool   `json:"email_verified"`
	}
	body, readErr := io.ReadAll(io.LimitReader(resp.Body, (64<<10)+1))
	if resp.StatusCode != http.StatusOK || readErr != nil || len(body) > 64<<10 || json.Unmarshal(body, &v) != nil || strings.TrimSpace(v.Subject) == "" || strings.TrimSpace(v.Email) == "" || !v.Verified {
		return "", "", ErrIdentity
	}
	return v.Subject, v.Email, nil
}
