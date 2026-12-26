package broker

import (
	"bytes"
	"context"
	"errors"
	"strings"
	"testing"
	"time"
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

func TestDispatchWithoutCapturePublication(t *testing.T) {
	for _, name := range []string{"nil candidate", "disabled", "backend error", "payload limit"} {
		t.Run(name, func(t *testing.T) {
			count, labels := 4, 64
			if name == "disabled" {
				count, labels = 0, 0
			}
			c, a, _ := clickCore(t, count, labels)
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
					if name == "nil candidate" {
						result.Screenshot = nil
					}
					if name == "backend error" {
						return result, errors.New("private backend error")
					}
					return result, nil
				},
			}
			want := Unknown
			if name == "nil candidate" || name == "disabled" {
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
			if len(c.clickCaptures) != 0 {
				t.Fatal("observation registered a click capture or fence")
			}
			if name == "payload limit" {
				// A fresh operation with the same capture ID can still publish.
				owned = []byte(envelope)
				if status, err := c.Dispatch(ctx, admit(t, c, a, 2)); status != Observed || err != nil || consumeClick(c, ctx, a, testClick) != nil {
					t.Fatal("failed Put burned capture ID")
				}
			}
		})
	}
}

func candidateFor(m clickCapture) *ScreenshotCandidate {
	return NewScreenshotCandidate(m.id, m.session, m.process, m.window, m.width, m.height)
}

func TestDispatchBlockedCapturePublication(t *testing.T) {
	for _, name := range []string{"just below", "at deadline", "cancel", "detach", "change"} {
		t.Run(name, func(t *testing.T) {
			c, a, clock := clickCore(t, 2, 64)
			other, err := c.Attach(id(2), trusted(), development(t))
			if err != nil {
				t.Fatal(err)
			}
			started, release := make(chan struct{}), make(chan struct{})
			c.backend = resultBackend{result: func(context.Context, Request) (ObservationResult, error) {
				close(started)
				<-release
				return ObservationResult{Envelope: []byte("payload"), Screenshot: candidateFor(testClick)}, nil
			}}
			ctx, cancel := context.WithCancel(context.Background())
			defer cancel()
			ticket := admit(t, c, a, 1)
			done := make(chan Status, 1)
			go func() {
				s, e := c.Dispatch(ctx, ticket)
				if e != nil {
					t.Error(e)
				}
				done <- s
			}()
			<-started
			want := Unknown
			switch name {
			case "just below":
				clock.advance(20*time.Second - time.Nanosecond)
				want = Observed
			case "at deadline":
				clock.advance(20 * time.Second)
				want = Observed
			case "cancel":
				cancel()
			case "detach":
				err = c.Detach(a)
			case "change":
				err = c.Change(a, func() {})
			}
			close(release)
			if got := <-done; got != want || err != nil {
				t.Fatalf("status %v, mutation error %v", got, err)
			}
			if name != "just below" {
				if len(c.clickCaptures) != 0 {
					t.Fatal("late publication retained a fence")
				}
				return
			}
			if consumeClick(c, ctx, other, testClick) != ErrDenied || consumeClick(c, ctx, a, testClick) != nil || consumeClick(c, ctx, a, testClick) != ErrDenied {
				t.Fatal("capture not attachment-bound and single-use")
			}
		})
	}
}

func TestDispatchRegistryRejectionPreservesObservation(t *testing.T) {
	for _, name := range []string{"duplicate", "quota"} {
		t.Run(name, func(t *testing.T) {
			c, a, clock := clickCore(t, 1, 64)
			start := clock.Now()
			deadline := start.Add(time.Second)
			if err := registerClick(c, a, testClick, start, deadline); err != nil {
				t.Fatal(err)
			}
			original := c.clickCaptures[testClickKey(testClick)]
			m := testClick
			m.width++
			if name == "quota" {
				m.id = "another"
			}
			c.backend = resultBackend{result: func(context.Context, Request) (ObservationResult, error) {
				return ObservationResult{Envelope: []byte("payload"), Screenshot: candidateFor(m)}, nil
			}}
			if s, err := c.Dispatch(context.Background(), admit(t, c, a, 1)); s != Observed || err != nil {
				t.Fatal("registry rejection impaired observation")
			}
			if data, err := c.Fetch(a, id(1)); err != nil || string(data) != "payload" {
				t.Fatal("lost payload")
			}
			if len(c.clickCaptures) != 1 || c.clickCaptures[testClickKey(testClick)] != original || original.deadline != deadline || consumeClick(c, context.Background(), a, testClick) != nil {
				t.Fatal("registry rejection changed existing capture")
			}
		})
	}
}
