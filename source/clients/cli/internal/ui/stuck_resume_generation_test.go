//go:build !windows

package ui

import (
	"crypto/sha256"
	"encoding/json"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"testing"

	"cercano/source/server/pkg/agentclient"
)

type stuckGenerationFixture struct {
	state, runtime, authority, generation string
	pathLog, generationLog                string
	stuck                                 DevHostSelection
	stuckServer, freshServer              *destinationResumeFixture
	// published and returned are the raw launcher records, open to tampering.
	published, returned map[string]any
}

// A development host published by the source launcher, whose PATH cercano is the
// source wrapper: it treats development-launch as terminal arguments.
func newStuckGenerationFixture(t *testing.T) *stuckGenerationFixture {
	t.Helper()
	root, err := filepath.EvalSymlinks(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	f := &stuckGenerationFixture{state: filepath.Join(root, "state"), runtime: filepath.Join(root, "runtime")}
	f.authority = filepath.Join(f.state, "shared", "config.yaml")
	f.generation = filepath.Join(f.state, "generations", strings.Repeat("a", 64))
	f.pathLog, f.generationLog = filepath.Join(root, "path.argv"), filepath.Join(root, "generation.argv")
	bin := filepath.Join(root, "bin")
	for _, dir := range []string{f.generation, f.runtime, bin} {
		if err := os.MkdirAll(dir, 0700); err != nil {
			t.Fatal(err)
		}
	}
	writeStuckFixture(t, filepath.Join(bin, "cercano"), "#!/bin/sh\nprintf '%s\\n' \"$@\" >> '"+f.pathLog+"'\necho 'source launcher started the interactive CLI' >&2\nexit 78\n")
	returned := filepath.Join(root, "fresh-selection.json")
	agent := "#!/bin/sh\nprintf '%s\\n' \"$@\" >> '" + f.generationLog + "'\nprintf '%s\\n' '" + returned + "'\n"
	writeStuckFixture(t, filepath.Join(f.generation, "cercano"), agent)
	manifest, _ := json.Marshal(map[string]any{"schema": 1, "generation": filepath.Base(f.generation), "build_id": "fixture",
		"binaries": map[string]any{"cercano": map[string]any{"sha256": fmt.Sprintf("%x", sha256.Sum256([]byte(agent))), "size": len(agent)}}})
	writeStuckFixture(t, filepath.Join(f.generation, "manifest.json"), string(manifest))

	t.Setenv("CERCANO_UI_CONFIG", filepath.Join(root, "ui.yaml"))
	t.Setenv("PATH", bin)
	t.Setenv("CERCANO_DEVELOPMENT_STATE", f.state)
	t.Setenv("CERCANO_RUNTIME_ROOT", f.runtime)
	t.Setenv("CERCANO_CONVERSATIONS_DB", "")
	t.Setenv("CERCANO_DEVELOPMENT_CONFIG_AUTHORITY", f.authority)

	var fresh DevHostSelection
	f.stuck, f.stuckServer = resumeFixture(t, false)
	f.stuckServer.stuckBusy = true
	fresh, f.freshServer = resumeFixtureHost(t, "C", false)
	f.freshServer.originalRecovery = true
	record := func(s *DevHostSelection) map[string]any {
		s.Identity.Store, s.ConfigAuthority = filepath.Join(f.state, "conversations.db"), f.authority
		data, _ := json.Marshal(s)
		var raw map[string]any
		if err := json.Unmarshal(data, &raw); err != nil {
			t.Fatal(err)
		}
		raw["Generation"] = f.generation
		return raw
	}
	f.published, f.returned = record(&f.stuck), record(&fresh)
	return f
}

func writeStuckFixture(t *testing.T, path, body string) {
	t.Helper()
	if err := os.WriteFile(path, []byte(body), 0700); err != nil {
		t.Fatal(err)
	}
}

// relaunch drives picker reopen -> refusal -> accepted consent -> launch.
func (f *stuckGenerationFixture) relaunch(t *testing.T) (Model, devHostResult) {
	t.Helper()
	published, _ := json.Marshal(f.published)
	writeStuckFixture(t, filepath.Join(f.state, "current-target.json"), string(published))
	returned, _ := json.Marshal(f.returned)
	writeStuckFixture(t, filepath.Join(filepath.Dir(f.state), "fresh-selection.json"), string(returned))
	m := New(&agentclient.Client{}, false).WithDevHost(f.stuck, "test")
	m, cmd := m.beginDevHostReopen("history")
	next, _ := m.applyDevHost(cmd().(devHostResult))
	m = next.(Model)
	if m.pendingConfirm == nil {
		t.Fatal("relaunch consent not prompted")
	}
	if _, err := os.Stat(f.generationLog); !os.IsNotExist(err) {
		t.Fatal("launched before consent")
	}
	confirm := m.pendingConfirm.onYes
	m, launch := confirm(m)
	if launch == nil {
		t.Fatal("accepted consent not actionable")
	}
	if _, again := confirm(m); again != nil {
		t.Fatal("relaunch consent accepted twice")
	}
	result := launch().(devHostResult)
	if argv, err := os.ReadFile(f.pathLog); !os.IsNotExist(err) {
		t.Fatalf("development relaunch ran PATH's source launcher: %q (result: %v)", argv, result.err)
	}
	return m, result
}

func TestStuckRelaunchUsesDevelopmentGeneration(t *testing.T) {
	f := newStuckGenerationFixture(t)
	m, result := f.relaunch(t)
	offer, ok := result.err.(*forcedResumeOffer)
	if !ok {
		t.Fatalf("fresh destination did not offer recovery: %v", result.err)
	}
	if !offer.latest || offer.destination.Identity.GetHost() != "C" || offer.requester.GetHost() != "C" || f.freshServer.request.GetRequester().GetHost() != "C" {
		t.Fatalf("recovery not bound to and requested by the fresh destination: %+v", offer)
	}
	want := strings.Join([]string{"development-launch", "--generation", f.generation, "--new-instance", "--state", f.state,
		"--runtime-root", f.runtime, "--config-authority", f.authority}, "\n") + "\n"
	if got, err := os.ReadFile(f.generationLog); err != nil || string(got) != want {
		t.Fatalf("generation launch arguments: %v\n%s", err, got)
	}
	if f.stuckServer.calls != 1 || f.freshServer.calls != 1 {
		t.Fatalf("resume calls: stuck=%d fresh=%d", f.stuckServer.calls, f.freshServer.calls)
	}
	// Termination still needs its own confirmation.
	next, _ := m.applyDevHost(result)
	if confirm := next.(Model).pendingConfirm; confirm == nil || confirm.title != "Terminate the old host and recover this conversation?" {
		t.Fatalf("standard recovery consent not prompted: %+v", confirm)
	}
}

// Declining the stop consent stops nothing. A retry reuses the fresh host already
// launched and asks for its own stop consent, also after /clear replaced the model.
func TestStuckRelaunchDeclinedStopCanBeRetried(t *testing.T) {
	f := newStuckGenerationFixture(t)
	f.freshServer.owner = "B"
	m, result := f.relaunch(t)
	// The launcher publishes the fresh host; this CLI stays attached to the stuck one.
	published, _ := json.Marshal(f.returned)
	writeStuckFixture(t, filepath.Join(f.state, "current-target.json"), string(published))
	offered := func(m Model, result devHostResult) Model {
		t.Helper()
		next, _ := m.applyDevHost(result)
		m = next.(Model)
		if m.pendingConfirm == nil || m.pendingConfirm.title != "Terminate the old host and recover this conversation?" {
			t.Fatalf("stop consent not prompted: %v", result.err)
		}
		return m
	}
	retry := func(m Model) (Model, devHostResult) {
		t.Helper()
		m, cmd := m.beginDevHostReopen("history")
		if cmd == nil {
			t.Fatalf("retry unavailable: %s", m.errMsg)
		}
		return m, cmd().(devHostResult)
	}
	m = offered(m, result)
	m, cmd := m.pendingConfirm.onNo(m)
	if cmd != nil || m.pendingConfirm != nil || m.devHost.busy || m.devHost.selection.Identity.GetHost() != "B" || f.freshServer.calls != 1 {
		t.Fatal("decline was not inert")
	}
	m = offered(retry(m))
	m, _ = m.pendingConfirm.onNo(m)

	cleared := f.stuck
	cleared.Conversation, cleared.Epoch = "cleared", "epoch"
	next, _ := m.applyDevHost(devHostResult{action: "reopen", selection: &cleared, client: &agentclient.Client{}})
	m = offered(retry(next.(Model)))

	// The accepted relaunch covers one conversation; others keep the server's guard.
	other := New(&agentclient.Client{}, false).WithDevHost(f.stuck, "test")
	other.devHost.relaunch = m.devHost.relaunch
	_, cmd = other.beginDevHostReopen("other")
	if _, ok := cmd().(devHostResult).err.(*forcedResumeOffer); ok || f.freshServer.request.GetRequester().GetHost() != "B" {
		t.Fatal("relaunch consent extended to another conversation")
	}

	_, confirm := m.pendingConfirm.onYes(m)
	if confirm == nil {
		t.Fatal("retried stop consent not actionable")
	}
	confirm()
	request := f.freshServer.request
	if f.freshServer.calls != 5 || !request.GetConfirmOriginalRecovery() || request.GetRecoveryChallenge() != "fresh-3" || request.GetRequester().GetHost() != "C" {
		t.Fatalf("stop consent not bound to the latest offer: calls=%d %+v", f.freshServer.calls, request)
	}
	if argv, err := os.ReadFile(f.generationLog); err != nil || strings.Count(string(argv), "development-launch\n") != 1 {
		t.Fatalf("retry launched another host: %v\n%s", err, argv)
	}
	if f.stuckServer.calls != 1 {
		t.Fatalf("stuck host resumed %d times", f.stuckServer.calls)
	}
}

func TestStuckRelaunchRefusesUnverifiedGeneration(t *testing.T) {
	for name, tc := range map[string]struct {
		tamper   func(*testing.T, *stuckGenerationFixture)
		launched bool
	}{
		"missing generation": {tamper: func(_ *testing.T, f *stuckGenerationFixture) { delete(f.published, "Generation") }},
		"outside state": {tamper: func(t *testing.T, f *stuckGenerationFixture) {
			moved := filepath.Join(filepath.Dir(f.state), filepath.Base(f.generation))
			if err := os.Rename(f.generation, moved); err != nil {
				t.Fatal(err)
			}
			f.published["Generation"] = moved
		}},
		"symlinked generation": {tamper: func(t *testing.T, f *stuckGenerationFixture) {
			link := filepath.Join(filepath.Dir(f.generation), strings.Repeat("b", 64))
			if err := os.Symlink(f.generation, link); err != nil {
				t.Fatal(err)
			}
			f.published["Generation"] = link
		}},
		"changed binary": {tamper: func(t *testing.T, f *stuckGenerationFixture) {
			writeStuckFixture(t, filepath.Join(f.generation, "cercano"), "#!/bin/sh\nexit 0\n")
		}},
		"different build": {tamper: func(t *testing.T, f *stuckGenerationFixture) {
			path := filepath.Join(f.generation, "manifest.json")
			data, err := os.ReadFile(path)
			if err != nil {
				t.Fatal(err)
			}
			writeStuckFixture(t, path, strings.Replace(string(data), `"build_id":"fixture"`, `"build_id":"other"`, 1))
		}},
		"missing authority":   {tamper: func(_ *testing.T, f *stuckGenerationFixture) { delete(f.published, "ConfigAuthority") }},
		"returned stuck host": {launched: true, tamper: func(_ *testing.T, f *stuckGenerationFixture) { f.returned = f.published }},
		"returned other build": {launched: true, tamper: func(_ *testing.T, f *stuckGenerationFixture) {
			f.returned["Identity"].(map[string]any)["build"] = "other"
		}},
		"returned other authority": {launched: true, tamper: func(_ *testing.T, f *stuckGenerationFixture) {
			f.returned["ConfigAuthority"] = filepath.Join(f.state, "config.yaml")
		}},
	} {
		t.Run(name, func(t *testing.T) {
			f := newStuckGenerationFixture(t)
			tc.tamper(t, f)
			_, result := f.relaunch(t)
			if result.err == nil {
				t.Fatal("accepted")
			}
			t.Log(result.err)
			if _, ok := result.err.(*forcedResumeOffer); ok || f.freshServer.calls != 0 || f.stuckServer.calls != 1 {
				t.Fatalf("resume attempted: %v", result.err)
			}
			if _, err := os.Stat(f.generationLog); (err == nil) != tc.launched {
				t.Fatalf("launched=%v, want %v", err == nil, tc.launched)
			}
		})
	}
}
