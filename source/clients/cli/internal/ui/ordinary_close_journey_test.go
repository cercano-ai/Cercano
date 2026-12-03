package ui

import (
	"bytes"
	"context"
	"os"
	"os/exec"
	"path/filepath"
	"strconv"
	"strings"
	"syscall"
	"testing"
	"time"

	tea "charm.land/bubbletea/v2"
	"google.golang.org/grpc/status"
)

func TestOrdinaryCloseJourney(t *testing.T) {
	binary := os.Getenv("CERCANO_RESUME_PROBE_BINARY")
	if binary == "" {
		t.Skip("requires explicit disposable server test binary")
	}
	isolateOrdinaryUI(t)
	root := t.TempDir()
	manifest := filepath.Join(root, "source.json")
	check := func(e error) {
		t.Helper()
		if e != nil {
			t.Fatal(e)
		}
	}
	cmd := exec.Command(binary, "-test.run=^TestOrdinaryCloseJourneyBridge$", "-test.timeout=55s")
	cmd.Env = []string{"HOME=" + root, "XDG_CONFIG_HOME=" + root, "TMPDIR=" + root, "PATH=/usr/bin:/bin", "CERCANO_DISABLE_CREDENTIALS=1", "CERCANO_ORDINARY_CLOSE_MANIFEST=" + manifest}
	if base := os.Getenv("CERCANO_CLOSE_PROBE_WORKER_BASE"); base != "" {
		cmd.Env = append(cmd.Env, "CERCANO_CLOSE_PROBE_WORKER_BASE="+base)
	}
	if denied := os.Getenv(closeJourneyDeniedPortsEnv); denied != "" {
		cmd.Env = append(cmd.Env, closeJourneyDeniedPortsEnv+"="+denied)
	}
	var log bytes.Buffer
	cmd.Stdout = &log
	cmd.Stderr = &log
	in, e := cmd.StdinPipe()
	check(e)
	check(cmd.Start())
	var workerPID int
	defer func() {
		in.Close()
		if err := cmd.Wait(); err != nil || t.Failed() {
			t.Logf("host %v: %s", err, log.String())
			if err != nil {
				t.Fail()
			}
		}
		if workerPID > 0 && syscall.Kill(workerPID, 0) != syscall.ESRCH {
			t.Errorf("worker %d still present after joined host teardown", workerPID)
		}
	}()
	ctx, cancel := context.WithTimeout(t.Context(), 25*time.Second)
	defer cancel()
	for {
		_, e = os.Stat(manifest)
		if e == nil {
			break
		}
		check(ctx.Err())
		time.Sleep(10 * time.Millisecond)
	}
	s, e := ReadDevHostSelection(manifest)
	check(e)
	old, e := s.Dial(ctx)
	check(e)
	defer old.Close()
	id := s.Conversation
	_, e = old.AttachConversation(ctx, id)
	check(e)
	m := New(old, false).WithDevHost(s, "fixture")
	stream, e := old.StreamChat(ctx, id, "private prompt", root)
	check(e)
	var final string
	for msg := range stream {
		check(msg.Err)
		if msg.Final != "" {
			final = msg.Final
		}
	}
	if final != "private answer" {
		t.Fatalf("unexpected final: %q", final)
	}
	quit, cmdQuit := m.runSlash("/quit")
	if _, ok := cmdQuit().(tea.QuitMsg); !ok || !quit.(Model).IntentionalExit() {
		t.Fatal("not intentional quit")
	}
	check(quit.(Model).CloseSession(ctx))
	opening, reopen := m.beginDevHostReopen(id)
	r := reopen().(devHostResult)
	check(r.err)
	if r.client == nil || r.selection.Identity.Host != "journey-destination" || r.selection.Epoch == s.Epoch || r.selection.Epoch == "" {
		t.Fatal("not ordinary fresh destination binding")
	}
	defer r.client.Close()
	_, e = r.client.AttachConversation(ctx, id)
	check(e)
	check(r.client.RenameConversation(ctx, id, "fresh"))
	if e = old.RenameConversation(ctx, id, "stale"); e == nil || status.Convert(e).Message() != "retained sessions or work prevent transition" {
		t.Fatalf("unexpected stale binding result: %v", e)
	}
	// Apply the actual result and drive just the history commands from the new
	// model (not unrelated startup subscriptions or a terminal event loop).
	next, _ := opening.applyDevHost(r)
	restored := next.(Model)
	if restored.pendingConfirm != nil || restored.agent != r.client {
		t.Fatal("unexpected confirmation or old client")
	}
	restored, hydrate := restored.beginAttachedResume(id)
	for _, command := range hydrate().(tea.BatchMsg) {
		if first, ok := command().(resumeViewportStreamMsg); ok {
			check(first.err)
			restored, _ = restored.applyProgressiveResumeEvent(first)
			for event := range first.ch {
				check(event.err)
				restored, _ = restored.applyProgressiveResumeEvent(event)
			}
		}
	}
	history := restored.resumeTurns
	if restored.resumeHydrating || restored.resumeBackfilling || len(history) != 2 || history[0].Role != "user" || history[0].Content != "private prompt" || history[1].Role != "assistant" || history[1].Content != "private answer" {
		t.Fatalf("restored model transcript: %+v", history)
	}
	check(r.client.ReleaseSession(ctx, r.selection.Identity))
	starts, e := os.ReadFile(manifest + ".turns")
	check(e)
	if len(strings.Fields(string(starts))) != 1 {
		t.Fatalf("unexpected worker turn count: %q", starts)
	}
	workerPID, e = strconv.Atoi(strings.TrimSpace(string(starts)))
	check(e)
	if workerPID <= 0 || workerPID == cmd.Process.Pid || workerPID == os.Getpid() {
		t.Fatalf("not a distinct worker PID: %d", workerPID)
	}
}
