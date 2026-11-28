//go:build darwin || linux

package server

import (
	"bytes"
	"path/filepath"
	"testing"
	"time"

	"cercano/source/server/internal/broker"
	"golang.org/x/sys/unix"
)

// The real constructor opens this FIFO as its normal file-backed writer. Fill
// it before construction so delivery cannot progress until the test drains it.
// No writer replacement or broker wiring is used in either construction path.
func TestGenerationDiagnosticConstructorsStalledFile(t *testing.T) {
	for _, early := range []bool{false, true} {
		for _, prepared := range []bool{false, true} {
			name := "ordinary"
			if prepared {
				name = "prepared"
			}
			if early {
				name += "/producer-timeout"
			}
			t.Run(name, func(t *testing.T) {
				path := filepath.Join(t.TempDir(), "failures.fifo")
				if err := unix.Mkfifo(path, 0600); err != nil {
					t.Fatal(err)
				}
				fd, err := unix.Open(path, unix.O_RDWR|unix.O_NONBLOCK, 0600)
				if err != nil {
					t.Fatal(err)
				}
				t.Cleanup(func() { _ = unix.Close(fd) })
				// Single-byte writes also fill any remaining space on platforms with small pipes.
				for {
					_, err = unix.Write(fd, []byte{'x'})
					if err == unix.EAGAIN {
						break
					}
					if err != nil {
						t.Fatal(err)
					}
				}
				s, _ := diagnosticConstructionAt(t, prepared, nil, path)
				stop, drained := make(chan struct{}), make(chan struct{})
				gate := make(chan struct{})
				fixture := newDiagnosticCleanup(t, s.failureLog, func() {
					close(gate)
					// Start only in cleanup: the assertion path must retain a full FIFO.
					go func() {
						defer close(drained)
						buf := make([]byte, 65536)
						for {
							select {
							case <-stop:
								return
							default:
							}
							_, e := unix.Read(fd, buf)
							if e != nil && e != unix.EAGAIN {
								return
							}
							time.Sleep(time.Millisecond)
						}
					}()
				}, func() { close(stop); waitDiagnosticDone(t, drained, "FIFO drainer") })
				owner, err := s.Retain(t.Context(), "conversation")
				if err != nil {
					t.Fatal(err)
				}
				done := make(chan broker.AdmissionSnapshot, 1)
				fixture.producerDone = make(chan struct{})
				entered := make(chan struct{})
				go func() {
					defer close(fixture.producerDone)
					close(entered)
					if early {
						<-gate
					}
					s.coexistence.mu.Lock()
					defer s.coexistence.mu.Unlock()
					for range 100 {
						ticket, e := s.coexistence.admission.AdmitWork(owner, broker.PersistenceWork)
						if e != nil {
							panic(e)
						}
						_ = ticket.PersistenceFailed(broker.CauseWrite)
					}
					done <- s.coexistence.admission.Snapshot(owner)
				}()
				if early {
					waitDiagnosticDone(t, entered, "FIFO producer entry")
					select {
					case <-fixture.producerDone:
						t.Fatal("producer escaped barrier")
					default:
					}
					// Equivalent to returning at the timeout: cleanup must join the
					// still-owned producer before closing writer/server/store/FD.
					return
				}
				select {
				case snap := <-done:
					got := snap.DiagnosticDelivery
					// Scheduling may leave the first record queued or in-flight. Both are pending;
					// neither is a receipt. With no drain, at least 67 real overflows are inevitable.
					if !got.Available || got.PendingDiagnostics < 32 || got.PendingDiagnostics > 33 || got.WriterLostEvents < 67 || got.WriterLostEvents+uint64(got.PendingDiagnostics) != 100 || got.WriterLostEvents != s.failureLog.LostEvents() || got.PendingDiagnostics != s.failureLog.PendingDiagnostics() {
						t.Fatalf("delivery: %+v", got)
					}
				case <-time.After(3 * time.Second):
					t.Fatal("lifecycle blocked on file sink")
				}
				deadline := time.Now().Add(3 * time.Second)
				var received []byte
				buf := make([]byte, 65536)
				for {
					n, e := unix.Read(fd, buf)
					if n > 0 {
						received = append(received, buf[:n]...)
					}
					if e != nil && e != unix.EAGAIN {
						t.Fatal(e)
					}
					if s.failureLog.PendingDiagnostics() == 0 && bytes.Contains(received, []byte(`"event":"lifecycle.ticket_uncertainty"`)) {
						break
					}
					if time.Now().After(deadline) {
						t.Fatal("constructor event not delivered after drain")
					}
					time.Sleep(time.Millisecond)
				}
			})
		}
	}
}
