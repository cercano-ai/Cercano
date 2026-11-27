package failurelog

import (
	"sync"
	"testing"
	"time"
)

type barrierSink struct {
	entered, release, closed chan struct{}
	once                     sync.Once
	short                    bool
}

func (s *barrierSink) Write(b []byte) (int, error) {
	s.once.Do(func() { close(s.entered) })
	<-s.release
	if s.short {
		return len(b) - 1, nil
	}
	return len(b), nil
}
func (s *barrierSink) Close() error { close(s.closed); return nil }
func await(t *testing.T, ch <-chan struct{}) {
	t.Helper()
	select {
	case <-ch:
	case <-time.After(3 * time.Second):
		t.Fatal("barrier timed out")
	}
}

func TestDiagnosticStalledSinkBoundedDeliveryAndClose(t *testing.T) {
	sink := &barrierSink{entered: make(chan struct{}), release: make(chan struct{}), closed: make(chan struct{})}
	w := &Writer{f: sink}
	w.LogDiagnostic("first", nil)
	await(t, sink.entered) // actual Write entered; no scheduling/timing inference
	var producer sync.Mutex
	done := make(chan struct{})
	go func() {
		producer.Lock()
		defer producer.Unlock()
		for i := 0; i < DiagnosticQueueLimit+7; i++ {
			w.LogDiagnostic("queued", Event{"i": i})
		}
		close(done)
	}()
	await(t, done)
	producer.Lock()
	producer.Unlock()
	if got := w.LostEvents(); got != 7 {
		t.Fatalf("queue loss=%d", got)
	}
	if got := w.PendingDiagnostics(); got != DiagnosticQueueLimit+1 {
		t.Fatalf("pending=%d", got)
	}
	closed := make(chan struct{})
	go func() { _ = w.Close(); close(closed) }()
	await(t, closed) // shutdown cannot join blocked I/O
	if got := w.LostEvents(); got != 7+DiagnosticQueueLimit {
		t.Fatalf("shutdown loss=%d", got)
	}
	w.LogDiagnostic("after_close", nil)
	if got := w.LostEvents(); got != 8+DiagnosticQueueLimit {
		t.Fatalf("closed loss=%d", got)
	}
	close(sink.release)
	await(t, sink.closed)
	if w.PendingDiagnostics() != 0 {
		t.Fatal("pending delivery not cleared")
	}
}

func TestDiagnosticShortWriteAndOversizeLoss(t *testing.T) {
	sink := &barrierSink{entered: make(chan struct{}), release: make(chan struct{}), closed: make(chan struct{}), short: true}
	w := &Writer{f: sink}
	w.LogDiagnostic("short", nil)
	await(t, sink.entered)
	close(sink.release)
	deadline := time.Now().Add(3 * time.Second)
	for w.PendingDiagnostics() != 0 && time.Now().Before(deadline) {
		time.Sleep(time.Millisecond)
	}
	if w.PendingDiagnostics() != 0 || w.LostEvents() != 1 {
		t.Fatalf("pending=%d lost=%d", w.PendingDiagnostics(), w.LostEvents())
	}
	w.LogDiagnostic("oversize", Event{"bounded": make([]byte, DiagnosticMaxBytes)})
	if w.LostEvents() != 2 {
		t.Fatal("oversize loss missing")
	}
	_ = w.Close()
	await(t, sink.closed)
}

func TestDiagnosticConcurrentCaptureClose(t *testing.T) {
	w, err := NewPrivateWriter(t.TempDir() + "/events")
	if err != nil {
		t.Fatal(err)
	}
	var wg sync.WaitGroup
	for i := 0; i < 8; i++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			for j := 0; j < 100; j++ {
				w.LogDiagnostic("race", nil)
			}
		}()
	}
	_ = w.Close()
	wg.Wait()
	if w.LostEvents() == 0 {
		t.Fatal("closed capture not accounted")
	}
}
