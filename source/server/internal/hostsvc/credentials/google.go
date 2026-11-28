package credentials

import (
	"context"
	"errors"
	"io/fs"
	"os"
	"path/filepath"
	"strings"

	"cercano/source/server/internal/filelock"
	"cercano/source/server/internal/secrets"
)

// OpenGoogleStore opens only the approved Google authority. It does not change
// the representation or coordination of any other provider. All Google native
// participants must use this adapter; raw legacy records are never adopted.
func OpenGoogleStore(ctx context.Context, connection string, options secrets.Options) (secrets.Store, error) {
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	if strings.TrimSpace(connection) == "" {
		return nil, ErrCoordination
	}
	if err := secrets.CheckAllowed(); err != nil {
		return nil, err
	}
	native, err := secrets.OpenKeychainWithOptions(options)
	if err != nil {
		return nil, err
	}
	home, err := os.UserHomeDir()
	if err != nil {
		return nil, ErrCoordination
	}
	return newGoogleStore(ctx, native, connection, filepath.Join(home, ".cercano", "google-credential-coordination-v1"), options)
}

type googleBackend struct {
	native secrets.Store
	key    string
}

func (b googleBackend) Read(key string) (string, error) {
	if err := secrets.CheckAllowed(); err != nil {
		return "", err
	}
	if key != b.key {
		return "", ErrCoordination
	}
	return b.native.Get(key)
}
func (b googleBackend) Replace(key, value string) error {
	if key != b.key {
		return ErrCoordination
	}
	if err := secrets.CheckMutation(b.native); err != nil {
		return err
	}
	return b.native.Set(key, value)
}
func (b googleBackend) Keys() ([]string, error) { return []string{b.key}, nil }

type googleStore struct {
	*CoordinatedStore
	native  secrets.Store
	options secrets.Options
}

func (s *googleStore) CheckMutation() error {
	if err := s.options.CheckMutation(); err != nil {
		return err
	}
	return secrets.CheckMutation(s.native)
}
func (s *googleStore) Set(k, v string) error {
	if err := s.CheckMutation(); err != nil {
		return err
	}
	return s.CoordinatedStore.Set(k, v)
}
func (s *googleStore) Delete(k string) error {
	if err := s.CheckMutation(); err != nil {
		return err
	}
	return s.CoordinatedStore.Delete(k)
}
func (s *googleStore) SetAtRevision(ctx context.Context, k, r, v string) error {
	if err := s.CheckMutation(); err != nil {
		return err
	}
	if r == "" {
		return ErrStale
	}
	return s.CoordinatedStore.SetAtRevision(ctx, k, r, v)
}
func (s *googleStore) DeleteAtRevision(ctx context.Context, k, r string) error {
	if err := s.CheckMutation(); err != nil {
		return err
	}
	return s.CoordinatedStore.DeleteAtRevision(ctx, k, r)
}
func (s *googleStore) RefreshSnapshot(ctx context.Context, k, r string, issuer func(context.Context, string) (string, error)) (secrets.CredentialSnapshot, error) {
	if err := s.CheckMutation(); err != nil {
		return secrets.CredentialSnapshot{}, err
	}
	return s.CoordinatedStore.RefreshSnapshot(ctx, k, r, issuer)
}

// newGoogleStore's root injection is package-private and reserved for mock tests.
// Production selects a stable home-relative path, never a config-generation root.
func newGoogleStore(ctx context.Context, native secrets.Store, connection, root string, options secrets.Options) (secrets.Store, error) {
	if native == nil || secrets.IsCoordinated(native) || strings.TrimSpace(connection) == "" || !filepath.IsAbs(root) {
		return nil, ErrCoordination
	}
	if err := secrets.CheckAllowed(); err != nil {
		return nil, err
	}
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	root = filepath.Clean(root)
	// The authority validates ownership and rename safety with no-follow,
	// directory-relative traversal; unsupported platforms fail closed.
	authority, err := filelock.NewPrivateAuthority(root)
	if err != nil {
		return nil, ErrCoordination
	}
	key := "google-workspace:" + connection
	coordinated, err := NewCoordinatedStore(googleBackend{native, key}, root)
	if err != nil {
		return nil, err
	}
	coordinated.privateAuthority = authority
	store := &googleStore{coordinated, native, options}
	unlock, err := coordinated.lock(ctx, key)
	if err != nil {
		return nil, err
	}
	defer unlock()
	raw, err := coordinated.backend.Read(key)
	if errors.Is(err, fs.ErrNotExist) {
		if err = store.CheckMutation(); err != nil {
			return nil, err
		}
		if err = ctx.Err(); err != nil {
			return nil, err
		}
		_, err = coordinated.write(key, "logged-out", "")
	} else if err == nil {
		_, err = decodeRecord(raw)
	} else {
		err = ErrCoordination
	}
	if err != nil {
		return nil, err
	}
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	return store, nil
}

func (s *googleStore) CredentialSnapshot(ctx context.Context, k string) (secrets.CredentialSnapshot, error) {
	r, err := s.snapshot(ctx, k)
	if err != nil {
		return secrets.CredentialSnapshot{}, err
	}
	snapshot := secrets.CredentialSnapshot{Payload: r.Payload, Revision: r.Revision}
	if r.State != "active" {
		return snapshot, fs.ErrNotExist
	}
	return snapshot, nil
}
