package failurelog

import (
	"sync"
	"testing"
	"time"
)

// The writer mutex is a deterministic stalled-sink barrier. A producer can
// hold an outer lifecycle/manager lock even though Admission.mu was released.
func TestSynchronousSinkHoldsProducerLock(t *testing.T) {
	w, err := NewWriter(t.TempDir() + "/events")
	if err != nil {
		t.Fatal(err)
	}
	defer w.Close()
	w.mu.Lock()
	var outer sync.Mutex
	entered, done := make(chan struct{}), make(chan struct{})
	go func() { outer.Lock(); close(entered); w.Log("probe", nil); outer.Unlock(); close(done) }()
	<-entered
	select {
	case <-done:
		t.Fatal("sink did not stall")
	case <-time.After(20 * time.Millisecond):
	}
	if outer.TryLock() {
		outer.Unlock()
		t.Fatal("producer lock unexpectedly available")
	}
	w.mu.Unlock()
	<-done
}
