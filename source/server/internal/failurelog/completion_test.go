package failurelog

import (
	"testing"
	"time"
)

type completionBarrierSink struct{ entered, release, closing, finish, returned chan struct{} }

func (s *completionBarrierSink) Write(b []byte) (int, error) {
	close(s.entered)
	<-s.release
	return len(b), nil
}
func (s *completionBarrierSink) Close() error {
	close(s.closing)
	<-s.finish
	defer close(s.returned)
	return nil
}
func awaitCompletion(t *testing.T, ch <-chan struct{}) {
	t.Helper()
	select {
	case <-ch:
	case <-time.After(3 * time.Second):
		t.Error("completion barrier timed out")
	}
}

// Characterize why neither Close nor pending==0 is a delivery-worker join.
func TestDiagnosticCompletionBarriers(t *testing.T) {
	s := &completionBarrierSink{make(chan struct{}), make(chan struct{}), make(chan struct{}), make(chan struct{}), make(chan struct{})}
	w := NewSinkWriter(s)
	released, finished := false, false
	t.Cleanup(func() {
		if !released {
			close(s.release)
		}
		if !finished {
			close(s.finish)
		}
		_ = w.Close()
		awaitCompletion(t, s.returned)
		awaitCompletion(t, w.DiagnosticDeliveryDone())
	})
	w.LogDiagnostic("probe", nil)
	awaitCompletion(t, s.entered)
	if err := w.Close(); err != nil {
		t.Fatal(err)
	}
	select {
	case <-s.closing:
		t.Fatal("Close joined or closed stalled sink")
	default:
	}
	if w.PendingDiagnostics() != 1 {
		t.Fatal("expected in-flight write")
	}
	close(s.release)
	released = true
	awaitCompletion(t, s.closing)
	if w.PendingDiagnostics() != 0 {
		t.Fatal("expected drained counter")
	}
	select {
	case <-s.returned:
		t.Fatal("sink Close unexpectedly completed")
	default:
	}
	select {
	case <-w.DiagnosticDeliveryDone():
		t.Fatal("worker completion before sink Close")
	default:
	}
	t.Log("Close returned with Write stalled; pending reached zero while sink Close remains blocked")
	close(s.finish)
	finished = true
	awaitCompletion(t, s.returned)
}
