package failurelog

import (
	"encoding/json"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"sync/atomic"
	"time"
)

// Writer appends one structured failure/degradation event per line. It records
// diagnostic metadata only: event classes, provider/model/tool names, IDs, and
// short sanitized messages. It must not receive prompt text, tool arguments,
// tool outputs, source snippets, API keys, or raw provider payloads.
type Writer struct {
	mu                sync.Mutex
	f                 io.WriteCloser
	lost              atomic.Uint64
	diagnosticMu      sync.Mutex
	diagnosticQueue   chan []byte
	diagnosticDone    chan struct{}
	diagnosticClosed  bool
	diagnosticPending atomic.Int64
}

// DefaultPath returns ~/.config/cercano/failures.jsonl.
func DefaultPath() string {
	if home, err := os.UserHomeDir(); err == nil && home != "" {
		return filepath.Join(home, ".config", "cercano", "failures.jsonl")
	}
	return "failures.jsonl"
}

// NewWriter opens path for append. Parent directories are created.
func NewWriter(path string) (*Writer, error) {
	if path == "" {
		path = DefaultPath()
	}
	if err := os.MkdirAll(filepath.Dir(path), 0o755); err != nil {
		return nil, err
	}
	f, err := os.OpenFile(path, os.O_CREATE|os.O_APPEND|os.O_WRONLY, 0o644)
	if err != nil {
		return nil, err
	}
	return &Writer{f: f}, nil
}

// NewPrivateWriter opens an explicit destination in an already prepared parent.
// Unlike NewWriter it never resolves a HOME default or creates directories.
func NewPrivateWriter(path string) (*Writer, error) {
	if path == "" {
		return nil, fmt.Errorf("private failure log requires a path")
	}
	f, err := os.OpenFile(path, os.O_CREATE|os.O_APPEND|os.O_WRONLY, 0o600)
	if err != nil {
		return nil, err
	}
	return &Writer{f: f}, nil
}

func (w *Writer) Close() error {
	if w == nil || w.f == nil {
		return nil
	}
	w.diagnosticMu.Lock()
	if w.diagnosticClosed {
		w.diagnosticMu.Unlock()
		return nil
	}
	w.diagnosticClosed = true
	if w.diagnosticQueue != nil {
		close(w.diagnosticQueue)
		for range w.diagnosticQueue {
			w.lost.Add(1)
			w.diagnosticPending.Add(-1)
		}
		w.diagnosticMu.Unlock()
		return nil
	}
	w.diagnosticMu.Unlock()
	return w.f.Close()
}

// Event is intentionally generic so call sites can add metadata as diagnostics
// needs evolve. Use stable snake_case keys and sanitized values only.
type Event map[string]any

// SanitizeMessage normalizes diagnostic messages to short single-line strings.
// Callers must still avoid passing prompt text, tool arguments, tool outputs,
// source snippets, API keys, or raw provider payloads.
func SanitizeMessage(s string) string {
	s = strings.TrimSpace(s)
	s = strings.Join(strings.Fields(s), " ")
	const max = 500
	if len(s) > max {
		s = s[:max] + "…"
	}
	return s
}

// Log appends a JSONL event. Logging is best-effort: invalid fields or write
// errors increment LostEvents and emit one payload-free stderr warning per writer.
// Loss reporting never calls Log recursively or changes the agent outcome.
func (w *Writer) Log(event string, fields Event) {
	if w == nil || w.f == nil {
		return
	}
	if fields == nil {
		fields = Event{}
	}
	fields["ts"] = time.Now().UTC().Format(time.RFC3339Nano)
	fields["event"] = event
	b, err := json.Marshal(fields)
	if err != nil {
		w.recordLoss()
		return
	}
	w.mu.Lock()
	defer w.mu.Unlock()
	n, err := w.f.Write(append(b, '\n'))
	if err != nil || n != len(b)+1 {
		w.recordLoss()
	}
}

// LostEvents is observable even when the destination is permanently unwritable.
func (w *Writer) LostEvents() uint64 {
	if w == nil {
		return 0
	}
	return w.lost.Load()
}
func (w *Writer) recordLoss() {
	if w.lost.Add(1) == 1 {
		// No event, fields, paths or raw OS errors escape via this fallback.
		fmt.Fprintln(os.Stderr, "cercano: failurelog event lost; inspect Writer.LostEvents for loss count")
	}
}
