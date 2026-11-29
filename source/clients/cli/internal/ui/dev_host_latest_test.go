package ui

import (
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"testing"

	"cercano/source/server/pkg/agentclient"
	pb "cercano/source/server/pkg/proto"
)

func TestExplicitResumeRefreshesLatestGeneration(t *testing.T) {
	t.Setenv("CERCANO_UI_CONFIG", filepath.Join(t.TempDir(), "ui.yaml"))
	latest, fixture := resumeFixture(t, false)
	state := t.TempDir()
	latest.Identity.Store = filepath.Join(state, "conversations.db")
	old := latest
	old.Identity = &pb.LifecycleIdentity{Host: "old", Build: "old-build", Contract: latest.Identity.Contract, Schema: latest.Identity.Schema, Store: latest.Identity.Store}
	old.Endpoint = "127.0.0.1:1"
	old.Conversation, old.Epoch = "old-conversation", "old-epoch"
	m := New(&agentclient.Client{}, false).WithDevHost(old, "test")
	_, cmd := m.beginDevHostReopen("history")
	// Publication after the UI command is created must still be observed.
	data, _ := json.Marshal(latest)
	if err := os.WriteFile(filepath.Join(state, "current-target.json"), data, 0600); err != nil {
		t.Fatal(err)
	}
	r := cmd().(devHostResult)
	if r.client != nil {
		defer r.client.Close()
	}
	if r.err != nil {
		t.Fatal(r.err)
	}
	if r.selection.Identity.Host != "B" || r.selection.Epoch != "new" || fixture.calls != 1 || fixture.request.Requester.Host != "old" {
		t.Fatalf("not refreshed: %+v", r)
	}
}

func TestExplicitResumeLatestFailureNeverFallsBack(t *testing.T) {
	for _, mode := range []string{"missing", "wrong-token", "wrong-identity", "wrong-store"} {
		t.Run(mode, func(t *testing.T) {
			t.Setenv("CERCANO_UI_CONFIG", filepath.Join(t.TempDir(), "ui.yaml"))
			latest, fixture := resumeFixture(t, false)
			state := t.TempDir()
			latest.Identity.Store = filepath.Join(state, "conversations.db")
			old := latest
			old.Identity = &pb.LifecycleIdentity{Host: "old", Build: "old", Store: latest.Identity.Store, Contract: latest.Identity.Contract, Schema: latest.Identity.Schema}
			if mode == "wrong-token" {
				latest.TokenFile = filepath.Join(state, "missing-token")
			}
			if mode == "wrong-identity" {
				latest.Identity = &pb.LifecycleIdentity{Host: "wrong", Build: "fixture", Store: old.Identity.Store, Contract: "fixture", Schema: 2}
			}
			if mode == "wrong-store" {
				latest.Identity = &pb.LifecycleIdentity{Host: "B", Build: "fixture", Store: "another-store", Contract: "fixture", Schema: 2}
			}
			if mode != "missing" {
				data, _ := json.Marshal(latest)
				if err := os.WriteFile(filepath.Join(state, "current-target.json"), data, 0600); err != nil {
					t.Fatal(err)
				}
			}
			m := New(&agentclient.Client{}, false).WithDevHost(old, "test")
			_, cmd := m.beginDevHostReopen("history")
			r := cmd().(devHostResult)
			if r.client != nil {
				r.client.Close()
			}
			if r.err == nil || r.client != nil || fixture.calls != 0 {
				t.Fatalf("failure fell back: %+v calls=%d", r, fixture.calls)
			}
		})
	}
}

func TestExplicitResumeRecoveryAndFreshCredentialFailure(t *testing.T) {
	for _, recovery := range []bool{false, true} {
		t.Run(fmt.Sprint(recovery), func(t *testing.T) {
			t.Setenv("CERCANO_UI_CONFIG", filepath.Join(t.TempDir(), "ui.yaml"))
			t.Setenv("CERCANO_DISABLE_CREDENTIALS", "1")
			latest, fixture := resumeFixture(t, false)
			fixture.originalRecovery = recovery
			fixture.credentialsEnabled = !recovery
			state := t.TempDir()
			latest.Identity.Store = filepath.Join(state, "conversations.db")
			data, _ := json.Marshal(latest)
			if err := os.WriteFile(filepath.Join(state, "current-target.json"), data, 0600); err != nil {
				t.Fatal(err)
			}
			m := New(&agentclient.Client{}, false).WithDevHost(latest, "test")
			_, cmd := m.beginDevHostReopen("history")
			r := cmd().(devHostResult)
			if r.client != nil {
				r.client.Close()
			}
			if r.err == nil || r.client != nil {
				t.Fatalf("unsafe resume accepted: %+v", r)
			}
			if recovery {
				offer, ok := r.err.(*forcedResumeOffer)
				if !ok {
					t.Fatalf("valid destination recovery was refused: %v", r.err)
				}
				offered, _ := m.applyDevHost(r)
				confirmed := offered.(Model)
				if confirmed.pendingConfirm == nil {
					t.Fatal("valid latest recovery not actionable")
				}
				_, staleCmd := confirmed.pendingConfirm.onYes(confirmed)
				if staleCmd == nil {
					t.Fatal("fresh consent not actionable")
				}
				// Consent queued before a newer publication must not contact the old destination.
				newer, _ := resumeFixture(t, false)
				newer.Identity.Store = latest.Identity.Store
				data, _ := json.Marshal(newer)
				if err := os.WriteFile(filepath.Join(state, "current-target.json"), data, 0600); err != nil {
					t.Fatal(err)
				}
				if staleCmd == nil {
					t.Fatal("missing confirmation command")
				}
				if got := staleCmd().(devHostResult); got.err == nil {
					t.Fatal("stale destination confirmed")
				}
				m.devHost.busy = false
				offer.original.Selection.TokenFile = "mismatched"
				refused, _ := m.offerContainedRecovery(offer)
				if refused.(Model).pendingConfirm != nil {
					t.Fatal("mismatched offer actionable")
				}
			}
			if !recovery && !errors.Is(r.err, agentclient.ErrCredentialIsolation) {
				t.Fatalf("missing fresh attestation: %v", r.err)
			}
		})
	}
}
