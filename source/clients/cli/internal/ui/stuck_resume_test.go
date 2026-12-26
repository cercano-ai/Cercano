package ui

import (
	"encoding/json"
	"os"
	"path/filepath"
	"strings"
	"testing"

	"cercano/source/server/pkg/agentclient"
	"cercano/source/server/pkg/devhostauth"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
)

// The same-host retained-work refusal (broker.ErrAdmissionBusy returned raw,
// because a host cannot offer recovery for itself) must reach the user as the
// relaunch-and-recover consent, never as a terminal dead end. Near-miss
// errors must NOT trigger the offer.
func TestStuckHostBusyDetection(t *testing.T) {
	busy := status.Error(codes.Unknown, "retained sessions or work prevent transition")
	if !stuckHostBusy(busy) {
		t.Fatal("exact retained-work refusal not detected")
	}
	for _, near := range []error{
		status.Error(codes.Unknown, "retained sessions or work prevent transition (extra)"),
		status.Error(codes.Unknown, "no pending terminal close for this owner"),
		status.Error(codes.Unknown, "still held by another process"),
		status.Error(codes.DeadlineExceeded, "retained sessions or work prevent transition"),
	} {
		if stuckHostBusy(near) {
			t.Fatalf("near-miss accepted: %v", near)
		}
	}
}

func TestStuckReopenOffersRelaunchConsent(t *testing.T) {
	t.Setenv("CERCANO_UI_CONFIG", filepath.Join(t.TempDir(), "ui.yaml"))
	dest, f := resumeFixture(t, false)
	f.stuckBusy = true
	state := t.TempDir()
	dest.Identity.Store = filepath.Join(state, "conversations.db")
	data, _ := json.Marshal(dest)
	if err := os.WriteFile(filepath.Join(state, "current-target.json"), data, 0600); err != nil {
		t.Fatal(err)
	}
	m := New(&agentclient.Client{}, false).WithDevHost(dest, "test")
	_, cmd := m.beginDevHostReopen("history")
	r := cmd().(devHostResult)
	offer, ok := r.err.(*stuckResumeOffer)
	if !ok {
		t.Fatalf("same-host busy refusal not offered as relaunch consent: %v", r.err)
	}
	if offer.conversation != "history" || offer.destination.Identity.GetHost() != "B" {
		t.Fatalf("offer not bound to the refused conversation and destination: %+v", offer)
	}
	next, _ := m.applyDevHost(r)
	confirmed := next.(Model)
	if confirmed.pendingConfirm == nil || confirmed.pendingConfirm.title != "Relaunch a fresh host and force-recover this conversation?" {
		t.Fatalf("relaunch consent not prompted: %+v", confirmed.pendingConfirm)
	}
	// Decline must leave everything untouched.
	declined, _ := confirmed.pendingConfirm.onNo(confirmed)
	if declined.pendingConfirm != nil {
		t.Fatal("decline did not clear the consent")
	}
}

// Accepting the relaunch consent starts a separate host instance (the old host
// stays untouched) and reruns the reopen on the fresh destination.
func TestStuckRelaunchRerunsReopenOnFreshDestination(t *testing.T) {
	t.Setenv("CERCANO_UI_CONFIG", filepath.Join(t.TempDir(), "ui.yaml"))
	root := t.TempDir()
	state := filepath.Join(root, "state")
	runtime := filepath.Join(root, "runtime")
	selection := filepath.Join(root, "fresh-selection.json")
	// The fake launcher must see --new-instance; the fresh destination is a
	// dead endpoint, proving the reopen targeted the fresh host.
	freshToken := filepath.Join(root, "fresh-token")
	if err := devhostauth.Create(freshToken); err != nil {
		t.Fatal(err)
	}
	fresh := `{"Identity":{"Host":"C","Build":"build-C","Contract":"c","Schema":1,"Store":"` + filepath.Join(state, "conversations.db") + `"},"Endpoint":"127.0.0.1:1","TokenFile":"` + freshToken + `"}`
	script := "#!/bin/sh\n[ \"$1\" = development-launch ] && [ \"$2\" = --installed ] && [ \"$3\" = --new-instance ] || exit 42\nprintf '%s\\n' '" + selection + "'\n"
	if err := os.MkdirAll(state, 0700); err != nil {
		t.Fatal(err)
	}
	if err := os.MkdirAll(runtime, 0700); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(root, "cercano"), []byte(script), 0700); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(selection, []byte(fresh), 0600); err != nil {
		t.Fatal(err)
	}
	t.Setenv("PATH", root)
	t.Setenv("CERCANO_DEVELOPMENT_STATE", state)
	t.Setenv("CERCANO_RUNTIME_ROOT", runtime)
	t.Setenv("CERCANO_CONVERSATIONS_DB", "")

	dest, f := resumeFixture(t, false)
	f.stuckBusy = true
	// Only a packaged host selects its agent through PATH.
	dest.Identity.Build = "installed-fixture"
	dest.Identity.Store = filepath.Join(state, "conversations.db")
	data, _ := json.Marshal(dest)
	if err := os.WriteFile(filepath.Join(state, "current-target.json"), data, 0600); err != nil {
		t.Fatal(err)
	}
	m := New(&agentclient.Client{}, false).WithDevHost(dest, "test")
	_, cmd := m.beginDevHostReopen("history")
	r := cmd().(devHostResult)
	if _, ok := r.err.(*stuckResumeOffer); !ok {
		t.Fatalf("expected stuck offer: %v", r.err)
	}
	next, _ := m.applyDevHost(r)
	confirmed := next.(Model)
	if confirmed.pendingConfirm == nil {
		t.Fatal("relaunch consent not prompted")
	}
	accepted, relaunch := confirmed.pendingConfirm.onYes(confirmed)
	if relaunch == nil {
		t.Fatal("accepted consent not actionable")
	}
	if accepted.devHost == nil || !accepted.devHost.busy {
		t.Fatal("relaunch did not fence lifecycle operations")
	}
	result := relaunch().(devHostResult)
	if result.err == nil {
		result.client.Close()
		t.Fatal("reopen on the dead fresh destination unexpectedly succeeded")
	}
	if stuckHostBusy(result.err) {
		t.Fatalf("relaunch recursed into the stuck offer: %v", result.err)
	}
	if _, ok := result.err.(*stuckResumeOffer); ok {
		t.Fatal("relaunch produced another stuck offer instead of rerunning on the fresh destination")
	}
	if !strings.Contains(result.err.Error(), "127.0.0.1:1") && !strings.Contains(strings.ToLower(result.err.Error()), "unavailable") && !strings.Contains(strings.ToLower(result.err.Error()), "connection") {
		t.Fatalf("rerun did not target the fresh destination endpoint: %v", result.err)
	}
	// The stuck destination received exactly the original refused resume.
	if f.calls != 1 {
		t.Fatalf("stuck destination resumed %d times", f.calls)
	}
}
