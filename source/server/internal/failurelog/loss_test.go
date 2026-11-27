package failurelog

import (
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func TestLossObservableNonrecursiveAndPrivate(t *testing.T) {
	// Do not run in parallel: stderr is process-wide.
	stderr, err := os.CreateTemp(t.TempDir(), "stderr")
	if err != nil {
		t.Fatal(err)
	}
	defer stderr.Close()
	old := os.Stderr
	os.Stderr = stderr
	defer func() { os.Stderr = old }()
	path := filepath.Join(t.TempDir(), "failures")
	w, err := NewPrivateWriter(path)
	if err != nil {
		t.Fatal(err)
	}
	w.Log("ok", nil)
	if w.LostEvents() != 0 {
		t.Fatal("successful event counted as lost")
	}
	w.Log("secret-event", Event{"secret-content": func() {}})
	if err := w.Close(); err != nil {
		t.Fatal(err)
	}
	for i := 0; i < 5; i++ {
		w.Log("secret-endpoint", Event{"credential": "secret-value"})
	}
	if w.LostEvents() != 6 {
		t.Fatalf("loss=%d", w.LostEvents())
	}
	b, err := os.ReadFile(stderr.Name())
	if err != nil {
		t.Fatal(err)
	}
	if strings.Count(string(b), "failurelog event lost") != 1 || strings.Contains(string(b), "secret") || strings.Contains(string(b), path) {
		t.Fatalf("unsafe or recursive fallback: %q", b)
	}
	var nilWriter *Writer
	if nilWriter.LostEvents() != 0 {
		t.Fatal("nil writer")
	}
}
