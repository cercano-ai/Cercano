package broker

import (
	"bytes"
	"context"
	"errors"
	"strings"
	"testing"
)

func TestScreenshotCandidateShape(t *testing.T) {
	capture := " " + strings.Repeat("é", 511) + " "
	session := " exact-session "
	got := NewScreenshotCandidate(capture, session, 1, 2, 3, 4)
	if got == nil || *got != (ScreenshotCandidate{capture, session, 1, 2, 3, 4}) {
		t.Fatal("boundary-sized evidence not preserved exactly")
	}
	for _, invalid := range []string{"", "\t ", "\xff", capture + "x"} {
		if NewScreenshotCandidate(invalid, session, 1, 2, 3, 4) != nil || NewScreenshotCandidate(capture, invalid, 1, 2, 3, 4) != nil {
			t.Fatal("invalid evidence label accepted")
		}
	}
	if NewScreenshotCandidate(capture, session, 0, 2, 3, 4) != nil || NewScreenshotCandidate(capture, session, 1, 2, 3, 0) != nil {
		t.Fatal("invalid evidence selectors or dimensions accepted")
	}
}

type resultBackend struct {
	backendFunc
	result func(context.Context, Request) (ObservationResult, error)
}

func (b resultBackend) ObserveResult(ctx context.Context, req Request) (ObservationResult, error) {
	return b.result(ctx, req)
}

func TestDispatchTypedResultDoesNotRegisterCapture(t *testing.T) {
	for _, name := range []string{"success", "canceled", "backend error", "payload limit"} {
		t.Run(name, func(t *testing.T) {
			// Registry enabled so absence of even a fence is meaningful.
			c, a, _ := clickCore(t, 4, 64)
			ctx, cancel := context.WithCancel(context.Background())
			defer cancel()
			const envelope = `{"capture_id":"private-id","screenshot_available":true}`
			owned := []byte(envelope)
			if name == "payload limit" {
				owned = bytes.Repeat([]byte("x"), 1025)
			}
			var calls int
			c.backend = resultBackend{
				backendFunc: func(context.Context, Request) ([]byte, error) {
					t.Fatal("unexpected legacy call")
					return nil, nil
				},
				result: func(_ context.Context, req Request) (ObservationResult, error) {
					calls++
					if req.Target != "SECRET target" {
						t.Fatal("broker changed target")
					}
					m := testClick
					result := ObservationResult{Envelope: owned, Screenshot: NewScreenshotCandidate(m.id, m.session, m.process, m.window, m.width, m.height)}
					if name == "canceled" {
						cancel() // A cancellation-uncooperative backend returns evidence anyway.
					}
					if name == "backend error" {
						return result, errors.New("private backend error")
					}
					return result, nil
				},
			}
			want := Unknown
			if name == "success" {
				want = Observed
			}
			if status, err := c.Dispatch(ctx, admit(t, c, a, 1)); err != nil || status != want || calls != 1 {
				t.Fatal("changed dispatch behavior")
			}
			if !bytes.Equal(owned, make([]byte, len(owned))) {
				t.Fatal("transferred envelope not cleared")
			}
			if got, err := c.Fetch(a, id(1)); want == Observed && (err != nil || string(got) != envelope) || want == Unknown && (err != ErrUnavailable || got != nil) {
				t.Fatal("changed payload publication")
			}
			c.mu.Lock()
			registered := len(c.clickCaptures)
			c.mu.Unlock()
			if registered != 0 {
				t.Fatal("observation registered a click capture or fence")
			}
		})
	}
}
