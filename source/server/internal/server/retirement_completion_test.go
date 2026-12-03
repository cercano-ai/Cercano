package server

import (
	"context"
	"errors"
	"sync/atomic"
	"testing"
	"testing/synctest"
	"time"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
)

type retirementGatedStore struct {
	conversation.Store
	release <-chan struct{}
}

func (s *retirementGatedStore) Close() error {
	<-s.release
	return nil
}

func TestRetirementSuccessPublishesSignalBeforeReturn(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		release := make(chan struct{})
		s := &Server{coexistence: &coexistenceLifecycle{
			admission: broker.NewAdmission("host"),
			retired:   make(chan struct{}),
			store:     &retirementGatedStore{release: release},
			options: CoexistenceOptions{
				CloseParticipation: func(context.Context) error { return nil },
			},
		}}
		retired := s.CoexistenceRetired()
		observe := func() {
			if err := s.RetireCoexistence(t.Context()); err != nil {
				t.Errorf("RetireCoexistence: %v", err)
				return
			}
			select {
			case <-retired:
			default:
				t.Error("retirement signal not visible on successful return")
			}
		}
		for range 4 {
			go observe()
		}
		// Let all concurrent observers block while store cleanup is gated.
		synctest.Wait()
		select {
		case <-retired:
			t.Error("retirement signaled before store cleanup completed")
		default:
		}
		close(release)
		synctest.Wait()
		observe() // A later caller also sees the retained success and signal.
		// Drain cleanup even if it published the signal too late.
		select {
		case <-retired:
		case <-time.After(time.Second):
			t.Error("retirement signal never published")
		}
	})
}

type retirementCountStore struct {
	conversation.Store
	closes atomic.Int32
}

func (s *retirementCountStore) Close() error { s.closes.Add(1); return s.Store.Close() }

func TestRetirementContinuesAfterCallerCancellation(t *testing.T) {
	s, _, _ := lifecycleFixture(t)
	st := &retirementCountStore{Store: s.coexistence.store}
	s.coexistence.store = st
	entered, release := make(chan struct{}), make(chan struct{})
	s.coexistence.options.CloseParticipation = func(ctx context.Context) error {
		close(entered)
		select {
		case <-release:
			return nil
		case <-ctx.Done():
			return ctx.Err()
		}
	}
	ctx, cancel := context.WithCancel(context.Background())
	result := make(chan error, 1)
	go func() { result <- s.RetireCoexistence(ctx) }()
	<-entered
	cancel()
	if err := <-result; !errors.Is(err, context.Canceled) {
		t.Fatal(err)
	}
	if st.closes.Load() != 0 {
		t.Fatal("store closed before participation")
	}
	close(release)
	if err := s.RetireCoexistence(context.Background()); err != nil {
		t.Fatal(err)
	}
	if err := s.RetireCoexistence(context.Background()); err != nil {
		t.Fatal(err)
	}
	if err := s.CloseCoexistenceStore(); err != nil {
		t.Fatal(err)
	}
	if st.closes.Load() != 1 {
		t.Fatalf("closes=%d", st.closes.Load())
	}
}

func TestRetirementFailureRetainsOutcome(t *testing.T) {
	s, _, _ := lifecycleFixture(t)
	st := &retirementCountStore{Store: s.coexistence.store}
	s.coexistence.store = st
	failure := errors.New("dispose failed")
	calls := 0
	s.coexistence.options.CloseParticipation = func(context.Context) error { calls++; return failure }
	for i := 0; i < 3; i++ {
		if err := s.RetireCoexistence(context.Background()); !errors.Is(err, failure) {
			t.Fatal(err)
		}
	}
	select {
	case <-s.CoexistenceRetired():
		t.Error("retirement signaled despite cleanup failure")
	default:
	}
	if calls != 1 || st.closes.Load() != 1 {
		t.Fatalf("participation=%d store=%d", calls, st.closes.Load())
	}
}
