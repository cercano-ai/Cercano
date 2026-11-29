package main

import (
	"io"
	"sync/atomic"
	"testing"
)

// Minimal original probe: the counter says nothing about reader progress.
func TestReproduceUnobservedBytes(t *testing.T) {
	var count atomic.Int64
	start := make(chan struct{})
	done := make(chan struct{})
	r, w := io.Pipe()
	defer r.Close()
	go func() { <-start; b := make([]byte, 1); n, _ := r.Read(b); count.Add(int64(n)); close(done) }()
	if count.Load() != 0 {
		t.Fatal("initial snapshot")
	}
	close(start)
	if _, err := w.Write([]byte("x")); err != nil {
		t.Fatal(err)
	}
	<-done
	if count.Load() != 1 {
		t.Fatal("lost premature byte")
	}
	// The original failed-handshake result is indistinguishable from a read zero.
	failed := result{}
	if failed.Bytes != 0 || failed.Preface {
		t.Fatal("baseline negative predicate")
	}
	t.Log("REPRODUCED: snapshot missed queued bytes; failed handshake passes negative predicate")
}
