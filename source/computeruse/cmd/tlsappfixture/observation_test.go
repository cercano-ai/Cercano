package main

import (
	"errors"
	"io"
	"net"
	"testing"
	"time"
)

type fakeTimeout struct{}

func (fakeTimeout) Error() string   { return "timeout" }
func (fakeTimeout) Timeout() bool   { return true }
func (fakeTimeout) Temporary() bool { return true }

// A timeout is not sufficient to resume unless it is also temporary.
type permanentTimeout struct{ fakeTimeout }

func (permanentTimeout) Temporary() bool { return false }

type fakeReader struct {
	data             []byte
	err              error
	reads, deadlines int
	failDeadline     int
	entered, release chan struct{}
}

func (f *fakeReader) SetReadDeadline(time.Time) error {
	f.deadlines++
	if f.failDeadline == f.deadlines {
		return errors.New("deadline failed")
	}
	return nil
}
func (f *fakeReader) Read(b []byte) (int, error) {
	f.reads++
	if f.entered != nil {
		close(f.entered)
		<-f.release
	}
	return copy(b, f.data), f.err
}
func TestObservationWaitsForRealRead(t *testing.T) {
	f := &fakeReader{data: []byte("premature"), entered: make(chan struct{}), release: make(chan struct{})}
	done := make(chan result, 1)
	go func() { r := result{HandshakeComplete: true}; _, _ = observe(f, &r, make([]byte, 24)); done <- r }()
	<-f.entered
	select {
	case <-done:
		t.Fatal("snapshot before read completed")
	default:
	}
	close(f.release)
	r := <-done
	if r.Bytes != 9 || !r.ReadAttempted || r.Observation != "read-completed" {
		t.Fatal(r)
	}
}
func TestInjectedReadOutcomes(t *testing.T) {
	for _, tc := range []struct {
		name        string
		err         error
		fail        int
		attempted   bool
		observation string
		wantErr     bool
	}{
		{"timeout-resumable", fakeTimeout{}, 0, true, "bounded-read-timeout", false},
		{"timeout-not-resumable", permanentTimeout{}, 0, true, "read-completed", true},
		{"eof", io.EOF, 0, true, "read-completed", true},
		{"callback-alert", &net.OpError{Op: "remote error", Err: errors.New("alert")}, 0, true, "read-completed", true},
		{"read-failed", errors.New("failed"), 0, true, "read-completed", true},
		{"reader-not-started", nil, 1, false, "deadline-failed", true},
		{"reset-failed", fakeTimeout{}, 2, true, "deadline-failed", true},
	} {
		t.Run(tc.name, func(t *testing.T) {
			f := &fakeReader{err: tc.err, failDeadline: tc.fail}
			r := result{HandshakeComplete: true}
			_, err := observe(f, &r, make([]byte, 24))
			if (err != nil) != tc.wantErr || r.ReadAttempted != tc.attempted || r.Observation != tc.observation || r.Bytes != 0 {
				t.Fatal(r, err)
			}
			if tc.err == io.EOF && terminal(tc.err) != "eof" {
				t.Fatal("EOF not covered")
			}
			if tc.name == "callback-alert" && terminal(err) != "alert" {
				t.Fatal("remote TLS alert not covered")
			}
		})
	}
	if terminal(fakeTimeout{}) != "timeout" || terminal(errors.New("failed")) != "read-failed" {
		t.Fatal("false rejection coverage")
	}
}
func TestHandshakeFailedOrStalledIsNotReadCoverage(t *testing.T) {
	ch := make(chan result, 1)
	ch <- result{Observation: "handshake-failed"}
	failed := awaitObservation(ch, time.Second)
	stalled := awaitObservation(ch, time.Millisecond)
	for _, r := range []result{failed, stalled} {
		if r.HandshakeComplete || r.ReadAttempted || r.Observation == "bounded-read-timeout" {
			t.Fatal(r)
		}
	}
	if stalled.Observation != "unobserved" {
		t.Fatal(stalled)
	}
}
