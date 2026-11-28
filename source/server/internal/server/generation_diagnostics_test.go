package server

import (
	"context"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"testing"
	"time"

	"cercano/source/server/internal/agent"
	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/compactiongen"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/failurelog"
	"cercano/source/server/internal/recap"
)

func diagnosticConstruction(t *testing.T, prepared bool, writer *failurelog.Writer) (*Server, string) {
	t.Helper()
	return diagnosticConstructionAt(t, prepared, writer, "")
}

func diagnosticConstructionAt(t *testing.T, prepared bool, writer *failurelog.Writer, logPath string) (*Server, string) {
	t.Helper()
	dir := t.TempDir()
	path := filepath.Join(dir, "store.db")
	if err := conversation.PrepareCoexistence(t.Context(), path); err != nil {
		t.Fatal(err)
	}
	options := CoexistenceOptions{StorePath: path, Host: "host", Build: "build", Contract: conversation.CurrentCoexistenceDeclaration(), Reload: func(context.Context, conversation.Store, *conversation.Ownership) error { return nil }, CloseParticipation: func(context.Context) error { return nil }}
	if logPath == "" {
		logPath = filepath.Join(dir, "failures")
	}
	var s *Server
	var err error
	if prepared {
		s, err = NewPreparedServer(t.Context(), PreparedServerOptions{Coexistence: options, RoutingPath: filepath.Join(dir, "routing"), FailurePath: logPath, Agent: func(st conversation.Store) (*agent.Agent, error) {
			return agent.NewAgent(nil, nil, agent.WithPersistentStore(st)), nil
		}}, nil, nil, nil, nil)
	} else {
		var lifecycle *Server
		lifecycle, err = NewCoexistenceServer(t.Context(), options)
		if err != nil {
			t.Fatal(err)
		}
		s = NewServerWithLogs(agent.NewAgent(nil, nil, agent.WithPersistentStore(lifecycle.coexistence.store)), nil, nil, nil, nil, filepath.Join(dir, "routing"), logPath)
		// Substitute only the server's sink before startup attachment, never wire the broker.
		if writer != nil {
			_ = s.failureLog.Close()
			s.failureLog = writer
		}
		err = s.AttachGenerationLifecycle(lifecycle, func(conversation.Store) (*recap.Generator, *compactiongen.Generator) { return nil, nil })
	}
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() {
		_ = s.Shutdown()
		for _, o := range s.coexistence.owners {
			_ = o.Close()
		}
		_ = s.coexistence.store.Close()
	})
	return s, logPath
}

func TestGenerationDiagnosticConstructors(t *testing.T) {
	for _, prepared := range []bool{false, true} {
		name := "ordinary"
		if prepared {
			name = "prepared"
		}
		t.Run(name, func(t *testing.T) {
			s, path := diagnosticConstruction(t, prepared, nil)
			owner, err := s.Retain(t.Context(), "conversation")
			if err != nil {
				t.Fatal(err)
			}
			ticket, err := s.coexistence.admission.AdmitWork(owner, broker.PersistenceWork)
			if err != nil {
				t.Fatal(err)
			}
			if err = ticket.PersistenceFailed(broker.CauseWrite); err != nil {
				t.Fatal(err)
			}
			deadline := time.Now().Add(3 * time.Second)
			for {
				b, err := os.ReadFile(path)
				if err == nil && strings.Contains(string(b), `"event":"lifecycle.ticket_uncertainty"`) && s.failureLog.PendingDiagnostics() == 0 {
					break
				}
				if time.Now().After(deadline) {
					t.Fatal("constructor uncertainty event not delivered")
				}
				time.Sleep(time.Millisecond)
			}
			// Real writer loss, not a fabricated broker counter.
			s.failureLog.Log("invalid", failurelog.Event{"invalid": make(chan int)})
			got := s.coexistence.admission.Snapshot(owner).DiagnosticDelivery
			if !got.Available || got.WriterLostEvents != s.failureLog.LostEvents() || got.WriterLostEvents != 1 || got.PendingDiagnostics != s.failureLog.PendingDiagnostics() {
				t.Fatalf("delivery: %+v", got)
			}
		})
	}
}

type generationDiagnosticSink struct {
	entered, release chan struct{}
	once             sync.Once
}

func (s *generationDiagnosticSink) Write(b []byte) (int, error) {
	s.once.Do(func() { close(s.entered) })
	<-s.release
	return len(b), nil
}
func (s *generationDiagnosticSink) Close() error { return nil }

func TestGenerationDiagnosticAttachmentStalledSink(t *testing.T) {
	sink := &generationDiagnosticSink{entered: make(chan struct{}), release: make(chan struct{})}
	defer close(sink.release)
	writer := failurelog.NewSinkWriter(sink)
	s, _ := diagnosticConstruction(t, false, writer)
	owner, err := s.Retain(t.Context(), "conversation")
	if err != nil {
		t.Fatal(err)
	}
	first, err := s.coexistence.admission.AdmitWork(owner, broker.PersistenceWork)
	if err != nil {
		t.Fatal(err)
	}
	first.RecordFailure(broker.FailureDiagnostic{Phase: broker.PhaseSave, Category: broker.CauseWrite, Mutation: broker.MutationAttemptedUncertain})
	cause := first.Diagnostic().FirstFailure
	if err = first.PersistenceFailed(broker.CauseWrite); err != nil {
		t.Fatal(err)
	}
	select {
	case <-sink.entered:
	case <-time.After(3 * time.Second):
		t.Fatal("constructor observer did not reach sink")
	}
	done := make(chan broker.AdmissionSnapshot, 1)
	go func() {
		// Exercise under the lifecycle lock as real ownership paths do.
		s.coexistence.mu.Lock()
		defer s.coexistence.mu.Unlock()
		for range 39 {
			ticket, e := s.coexistence.admission.AdmitWork(owner, broker.PersistenceWork)
			if e != nil {
				panic(e)
			}
			_ = ticket.PersistenceFailed()
		}
		first.RecordFailure(broker.FailureDiagnostic{Phase: broker.PhaseInference})
		done <- s.coexistence.admission.Snapshot(owner)
	}()
	select {
	case snap := <-done:
		got := snap.DiagnosticDelivery
		if !got.Available || got.WriterLostEvents != 7 || got.PendingDiagnostics != 33 || got.WriterLostEvents != writer.LostEvents() || got.PendingDiagnostics != writer.PendingDiagnostics() {
			t.Fatalf("delivery: %+v", got)
		}
		if first.Diagnostic().FirstFailure != cause || first.Diagnostic().OriginalOwner != owner {
			t.Fatal("original cause/owner changed")
		}
	case <-time.After(3 * time.Second):
		t.Fatal("lifecycle blocked on sink")
	}
}

func TestGenerationDiagnosticConstructorsAbsentLogger(t *testing.T) {
	for _, prepared := range []bool{false, true} {
		name := "ordinary"
		if prepared {
			name = "prepared"
		}
		t.Run(name, func(t *testing.T) {
			// A directory is an invalid file sink; constructors retain their existing
			// best-effort logger-open behavior, without a typed-nil available reader.
			s, _ := diagnosticConstructionAt(t, prepared, nil, t.TempDir())
			if s.failureLog != nil {
				t.Fatal("expected absent logger")
			}
			owner, err := s.Retain(t.Context(), "conversation")
			if err != nil {
				t.Fatal(err)
			}
			ticket, err := s.coexistence.admission.AdmitWork(owner, broker.PersistenceWork)
			if err != nil {
				t.Fatal(err)
			}
			if err := ticket.PersistenceFailed(broker.CauseWrite); err != nil {
				t.Fatal(err)
			}
			if got := s.coexistence.admission.Snapshot(owner).DiagnosticDelivery; got.Available || got.WriterLostEvents != 0 || got.PendingDiagnostics != 0 {
				t.Fatalf("absent delivery: %+v", got)
			}
		})
	}
}
