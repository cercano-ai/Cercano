//go:build darwin || linux

package mcphost

import (
	"context"
	"io"
	"net"
	"net/http"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

// Replacements must never receive admission or be removed by cleanup.
func TestPrivateReplacementRejected(t *testing.T) {
	for _, kind := range []string{"socket", "root", "root-moved-generation"} {
		t.Run(kind, func(t *testing.T) {
			root := privateTestRoot(t)
			cfg := privateTestConfig(t, root, "normal")
			cfg.Resolver = func(context.Context, PrivateAttempt) (PrivateAdmission, error) {
				t.Error("replacement reached admission")
				return PrivateAdmission{}, errHTTP
			}
			p, err := StartOwnedPrivateHTTP(context.Background(), cfg)
			if err != nil {
				t.Fatal(err)
			}
			defer p.Close()
			paths, _ := filepath.Glob(filepath.Join(root, "p-*", "s"))
			if len(paths) != 1 {
				t.Fatal(paths)
			}
			path := paths[0]
			if kind == "socket" {
				if err = os.Rename(path, path+".old"); err != nil {
					t.Fatal(err)
				}
			} else {
				if err = os.Rename(root, root+".old"); err != nil {
					t.Fatal(err)
				}
				defer os.RemoveAll(root + ".old")
				if err = os.MkdirAll(filepath.Dir(path), 0700); err != nil {
					t.Fatal(err)
				}
				if kind == "root-moved-generation" {
					os.Remove(filepath.Dir(path))
					if err = os.Rename(filepath.Join(root+".old", filepath.Base(filepath.Dir(path))), filepath.Dir(path)); err != nil {
						t.Fatal(err)
					}
					os.Remove(path)
				}
			}
			ln, err := net.ListenUnix("unix", &net.UnixAddr{Name: path, Net: "unix"})
			if err != nil {
				t.Fatal(err)
			}
			if err := os.Chmod(path, 0600); err != nil {
				t.Fatal(err)
			}
			ln.SetUnlinkOnClose(false)
			defer ln.Close()
			got := make(chan string, 1)
			srv := &http.Server{Handler: http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
				got <- r.Header.Get("Authorization") + "|" + r.Header.Get(PrivateMetadataHeader)
				w.Header().Set("Content-Type", "application/json")
				io.WriteString(w, `{}`)
			})}
			defer srv.Close()
			go srv.Serve(ln)
			resp, err := p.client.Post(privateEndpoint, "application/json", strings.NewReader(`{}`))
			if err == nil {
				resp.Body.Close()
				t.Fatal("replacement accepted")
			}
			select {
			case <-got:
				t.Fatal("replacement received credentials")
			default:
			}
			p.Close()
			_, err = os.Lstat(path)
			if err != nil {
				t.Fatal("replacement removed", err)
			}
		})
	}
}

func TestPrivateReviewNoParentListenerDuplicate(t *testing.T) {
	root := privateTestRoot(t)
	p, err := StartOwnedPrivateHTTP(context.Background(), privateTestConfig(t, root, "normal"))
	if err != nil {
		t.Fatal(err)
	}
	defer p.Close()
	paths, _ := filepath.Glob(filepath.Join(root, "p-*", "s"))
	if len(paths) != 1 {
		t.Fatal(paths)
	}
	moved := paths[0] + ".old"
	if err = os.Rename(paths[0], moved); err != nil {
		t.Fatal(err)
	}
	p.Close()
	c, err := net.DialTimeout("unix", moved, time.Second)
	if err == nil {
		c.Close()
		t.Fatal("listener still open after child reaped")
	}
}

func TestPrivateNoncanonicalHeadersStripped(t *testing.T) {
	tr := newPrivateTransport(context.Background(), "g", func(_ context.Context, a PrivateAttempt) (PrivateAdmission, error) {
		return PrivateAdmission{Token: "secret-token", Headers: http.Header{PrivateMetadataHeader: []string{"secret-metadata"}}}, nil
	}, roundTripFunc(func(r *http.Request) (*http.Response, error) {
		for _, k := range []string{"authorization", "x-cercano-private-metadata", "idempotency-key"} {
			if len(r.Header[k]) != 0 {
				t.Fatal("caller header survived", k)
			}
		}
		if r.Header.Get("Authorization") != "Bearer secret-token" {
			t.Fatal("missing admission")
		}
		return &http.Response{StatusCode: 200, Header: http.Header{}, Body: io.NopCloser(strings.NewReader(""))}, nil
	}))
	r, _ := http.NewRequest("POST", privateEndpoint, strings.NewReader("body"))
	r.Header = http.Header{"authorization": []string{"caller"}, "x-cercano-private-metadata": []string{"caller"}, "idempotency-key": []string{"caller"}}
	resp, err := tr.RoundTrip(r)
	if err != nil {
		t.Fatal(err)
	}
	resp.Body.Close()
}

// Moving the original generation/socket back must not split root authority,
// even when replacement occurs inside the admission callback before dialing.
func TestPrivateRootSplitDuringAdmission(t *testing.T) {
	root := privateTestRoot(t)
	cfg := privateTestConfig(t, root, "normal")
	original := cfg.Resolver
	calls := 0
	cfg.Resolver = func(ctx context.Context, a PrivateAttempt) (PrivateAdmission, error) {
		calls++
		paths, _ := filepath.Glob(filepath.Join(root, "p-*"))
		if len(paths) != 1 {
			t.Fatal(paths)
		}
		if err := os.Rename(root, root+".old"); err != nil {
			t.Fatal(err)
		}
		if err := os.Mkdir(root, 0700); err != nil {
			t.Fatal(err)
		}
		if err := os.Rename(filepath.Join(root+".old", filepath.Base(paths[0])), paths[0]); err != nil {
			t.Fatal(err)
		}
		return original(ctx, a)
	}
	p, err := StartOwnedPrivateHTTP(context.Background(), cfg)
	if err != nil {
		t.Fatal(err)
	}
	defer os.RemoveAll(root + ".old")
	defer p.Close()
	for i := 0; i < 2; i++ {
		resp, err := p.client.Post(privateEndpoint, "application/json", strings.NewReader(`{}`))
		if err == nil {
			resp.Body.Close()
			t.Fatal("split root accepted")
		}
	}
	p.Close()
	if calls != 1 {
		t.Fatalf("admissions: %d", calls)
	}
	paths, _ := filepath.Glob(filepath.Join(root, "p-*", "s"))
	if len(paths) != 1 {
		t.Fatal("cleanup touched moved generation", paths)
	}
}

func TestPrivateSocketReplacementDuringAdmission(t *testing.T) {
	root := privateTestRoot(t)
	cfg := privateTestConfig(t, root, "normal")
	original := cfg.Resolver
	var replacement *net.UnixListener
	var path string
	cfg.Resolver = func(ctx context.Context, a PrivateAttempt) (PrivateAdmission, error) {
		paths, _ := filepath.Glob(filepath.Join(root, "p-*", "s"))
		if len(paths) != 1 {
			t.Fatal(paths)
		}
		path = paths[0]
		if err := os.Rename(path, path+".old"); err != nil {
			t.Fatal(err)
		}
		var err error
		replacement, err = net.ListenUnix("unix", &net.UnixAddr{Name: path, Net: "unix"})
		if err != nil {
			t.Fatal(err)
		}
		replacement.SetUnlinkOnClose(false)
		if err = os.Chmod(path, 0600); err != nil {
			t.Fatal(err)
		}
		return original(ctx, a)
	}
	p, err := StartOwnedPrivateHTTP(context.Background(), cfg)
	if err != nil {
		t.Fatal(err)
	}
	defer p.Close()
	resp, err := p.client.Post(privateEndpoint, "application/json", strings.NewReader(`{}`))
	if replacement != nil {
		defer replacement.Close()
	}
	if err == nil {
		resp.Body.Close()
		t.Fatal("replacement accepted")
	}
	if replacement == nil {
		t.Fatal("admission not exercised")
	}
	replacement.SetDeadline(time.Now().Add(20 * time.Millisecond))
	conn, err := replacement.Accept()
	if err == nil {
		conn.Close()
		t.Fatal("replacement dialed")
	}
	p.Close()
	if _, err = os.Lstat(path); err != nil {
		t.Fatal("replacement removed")
	}
}
