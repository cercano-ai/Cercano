package failurelog

import (
	"encoding/json"
	"io"
	"time"
)

// DiagnosticQueueLimit bounds queued records, in addition to one delivery in
// flight. DiagnosticMaxBytes bounds each retained encoded record.
const DiagnosticQueueLimit = 32
const DiagnosticMaxBytes = 64 * 1024

// LogDiagnostic captures an immutable record without waiting for the sink.
// Use only bounded diagnostic metadata. Unlike Log, it never writes stderr on
// loss: even stderr can block while a producer holds a lifecycle/manager lock.
// One lazily started worker per Writer delivers records. Close drops queued
// records and requests file closure without joining a potentially stalled worker.
// A permanently stalled sink can retain at most that one worker, not producers.
func (w *Writer) LogDiagnostic(event string, fields Event) {
	if w == nil {
		return
	}
	copyFields := make(Event, len(fields)+2)
	for k, v := range fields {
		copyFields[k] = v
	}
	copyFields["ts"] = time.Now().UTC().Format(time.RFC3339Nano)
	copyFields["event"] = event
	b, err := json.Marshal(copyFields)
	if err != nil || len(b)+1 > DiagnosticMaxBytes {
		w.lost.Add(1)
		return
	}
	b = append(b, '\n')
	// This lock guards only queue setup/close/enqueue, never I/O or a wait.
	w.diagnosticMu.Lock()
	defer w.diagnosticMu.Unlock()
	if w.diagnosticClosed || w.f == nil {
		w.lost.Add(1)
		return
	}
	if w.diagnosticQueue == nil {
		w.diagnosticQueue = make(chan []byte, DiagnosticQueueLimit)
		w.diagnosticDone = make(chan struct{})
		go w.deliverDiagnostics(w.diagnosticQueue)
	}
	w.diagnosticPending.Add(1)
	select {
	case w.diagnosticQueue <- b:
	default:
		w.diagnosticPending.Add(-1)
		w.lost.Add(1)
	}
}

func (w *Writer) deliverDiagnostics(queue <-chan []byte) {
	defer close(w.diagnosticDone)
	defer w.f.Close()
	for b := range queue {
		w.mu.Lock()
		n, err := w.f.Write(b)
		w.mu.Unlock()
		if err != nil || n != len(b) {
			w.lost.Add(1)
		}
		w.diagnosticPending.Add(-1)
	}
}

// PendingDiagnostics includes queued and in-flight delivery, not successful
// durability. Callers must never wait for this counter under producer locks.
func (w *Writer) PendingDiagnostics() int64 {
	if w == nil {
		return 0
	}
	return w.diagnosticPending.Load()
}

// NewSinkWriter takes ownership of sink. It supports the same synchronous Log
// and bounded asynchronous LogDiagnostic delivery as file-backed writers.
// Close never joins an active diagnostic worker; sink closure follows delivery.
func NewSinkWriter(sink io.WriteCloser) *Writer { return &Writer{f: sink} }

// DiagnosticDeliveryDone observes completion of the lazily started delivery
// worker, including sink Close. It returns nil if no worker has been started.
// Observe after producers have stopped and Close has been requested. This does
// not request shutdown or join; a stalled sink can leave the channel open forever.
func (w *Writer) DiagnosticDeliveryDone() <-chan struct{} {
	if w == nil {
		return nil
	}
	w.diagnosticMu.Lock()
	defer w.diagnosticMu.Unlock()
	return w.diagnosticDone
}
