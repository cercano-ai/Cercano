package payloads

import (
	"bytes"
	"fmt"
	"strings"
	"sync"
	"testing"
	"time"
)

type fakeTimer struct {
	clock   *fakeRuntime
	at      time.Time
	f       func()
	stopped bool
}

func (t *fakeTimer) Stop() bool {
	t.clock.mu.Lock()
	defer t.clock.mu.Unlock()
	old := t.stopped
	t.stopped = true
	return !old
}

type fakeRuntime struct {
	mu     sync.Mutex
	now    time.Time
	timers []*fakeTimer
}

func newRuntime() *fakeRuntime        { return &fakeRuntime{now: time.Unix(1000, 0)} }
func (r *fakeRuntime) Now() time.Time { r.mu.Lock(); defer r.mu.Unlock(); return r.now }
func (r *fakeRuntime) AfterFunc(d time.Duration, f func()) Timer {
	r.mu.Lock()
	defer r.mu.Unlock()
	t := &fakeTimer{clock: r, at: r.now.Add(d), f: f}
	r.timers = append(r.timers, t)
	return t
}

// advance can withhold callbacks to model a delayed scheduler independently of time.
func (r *fakeRuntime) advance(d time.Duration, fire bool) {
	r.mu.Lock()
	r.now = r.now.Add(d)
	r.mu.Unlock()
	if !fire {
		return
	}
	for {
		r.mu.Lock()
		var callbacks []func()
		for _, t := range r.timers {
			if !t.stopped && !r.now.Before(t.at) {
				t.stopped = true
				callbacks = append(callbacks, t.f)
			}
		}
		r.mu.Unlock()
		if len(callbacks) == 0 {
			return
		}
		for _, f := range callbacks {
			f()
		}
	}
}
func key(c, a, o byte) Key {
	var k Key
	k.Client[0] = c
	k.Attachment[0] = a
	k.Operation[0] = o
	return k
}
func limits() Limits {
	return Limits{MaxPayloadBytes: 8, MaxClientBytes: 16, MaxTotalBytes: 32, MaxClientEntries: 4, MaxTotalEntries: 8}
}
func store(t *testing.T, l Limits, r Runtime) *Store {
	t.Helper()
	s, e := New(l, MaxRetention, r)
	if e != nil {
		t.Fatal(e)
	}
	t.Cleanup(func() { _ = s.Close() })
	return s
}
func put(t *testing.T, s *Store, k Key, b string) {
	t.Helper()
	if e := s.Put(k, []byte(b)); e != nil {
		t.Fatal(e)
	}
}
func wantError(t *testing.T, got, want error) {
	t.Helper()
	if got != want {
		t.Fatalf("error = %v, want %v", got, want)
	}
}
func absent(t *testing.T, s *Store, k Key) {
	t.Helper()
	b, e := s.Get(k)
	wantError(t, e, ErrUnavailable)
	if b != nil {
		t.Fatal("unavailable returned bytes")
	}
}
func assertEmpty(t *testing.T, s *Store) {
	t.Helper()
	s.mu.Lock()
	defer s.mu.Unlock()
	if len(s.entries) != 0 || len(s.clients) != 0 || s.bytes != 0 {
		t.Fatal("owned payload state remains")
	}
}

func TestExpiryBoundaryAndNoReads(t *testing.T) {
	for _, fire := range []bool{false, true} {
		t.Run(fmt.Sprint(fire), func(t *testing.T) {
			r := newRuntime()
			s := store(t, limits(), r)
			k := key(1, 1, 1)
			put(t, s, k, "secret")
			s.mu.Lock()
			owned := s.entries[k].bytes
			s.mu.Unlock()
			r.advance(MaxRetention-time.Nanosecond, fire)
			b, e := s.Get(k)
			if e != nil || string(b) != "secret" {
				t.Fatal("premature expiry")
			}
			r.advance(time.Nanosecond, fire)
			if fire {
				assertEmpty(t, s)
				if !bytes.Equal(owned, make([]byte, len(owned))) {
					t.Fatal("buffer not cleared by scheduled cleanup")
				}
			}
			absent(t, s, k)
			assertEmpty(t, s)
		})
	}
	// No reads or other store methods at all until after the cleanup assertion.
	r := newRuntime()
	s := store(t, limits(), r)
	put(t, s, key(1, 1, 1), "secret")
	r.advance(MaxRetention, true)
	assertEmpty(t, s)
}

func TestEarlyReleaseAndIsolation(t *testing.T) {
	for _, method := range []string{"ack", "detach", "revoke"} {
		t.Run(method, func(t *testing.T) {
			r := newRuntime()
			s := store(t, limits(), r)
			k := key(1, 1, 1)
			sameAttachment := key(1, 1, 2)
			otherAttachment := key(1, 2, 1)
			otherClient := key(2, 1, 1)
			for _, k := range []Key{k, sameAttachment, otherAttachment, otherClient} {
				put(t, s, k, "x")
			}
			owned := s.entries[k].bytes
			var e error
			switch method {
			case "ack":
				e = s.Acknowledge(k)
			case "detach":
				e = s.Detach(k.Client, k.Attachment)
			case "revoke":
				e = s.RevokeClient(k.Client)
			}
			wantError(t, e, nil)
			if !bytes.Equal(owned, make([]byte, len(owned))) {
				t.Fatal("early release did not clear owned buffer")
			}
			absent(t, s, k)
			for _, candidate := range []Key{sameAttachment, otherAttachment, otherClient} {
				released := candidate.Client == k.Client && (method == "revoke" || (method == "detach" && candidate.Attachment == k.Attachment))
				if released {
					absent(t, s, candidate)
				} else if _, e := s.Get(candidate); e != nil {
					t.Fatal("unrelated payload released")
				}
			}
			// These are release helpers, not deny registries or operation replay fences.
			put(t, s, k, "new")
		})
	}
}

func TestCopyAndDuplicate(t *testing.T) {
	r := newRuntime()
	s := store(t, limits(), r)
	k := key(1, 1, 1)
	input := []byte("secret")
	wantError(t, s.Put(k, input), nil)
	input[0] = 'X'
	output, e := s.Get(k)
	wantError(t, e, nil)
	if string(output) != "secret" {
		t.Fatal("input aliased")
	}
	output[0] = 'Y'
	r.advance(30*time.Second, true)
	wantError(t, s.Put(k, []byte("replace")), ErrDuplicate)
	output, e = s.Get(k)
	wantError(t, e, nil)
	if string(output) != "secret" {
		t.Fatal("output aliased or duplicate overwrote")
	}
	r.advance(30*time.Second, true)
	absent(t, s, k)
	put(t, s, k, "reuse")
}

func TestCapacity(t *testing.T) {
	cases := []struct {
		name     string
		l        Limits
		initial  []Key
		data     string
		next     Key
		nextData string
	}{
		{"payload", limits(), nil, "", key(1, 1, 1), "123456789"},
		{"client bytes", Limits{8, 8, 32, 4, 8}, []Key{key(1, 1, 1)}, "12345678", key(1, 2, 2), "x"},
		{"total bytes", Limits{8, 16, 8, 4, 8}, []Key{key(1, 1, 1)}, "12345678", key(2, 1, 2), "x"},
		{"client entries", Limits{8, 16, 32, 1, 8}, []Key{key(1, 1, 1)}, "", key(1, 2, 2), ""},
		{"total entries", Limits{8, 16, 32, 4, 1}, []Key{key(1, 1, 1)}, "", key(2, 1, 2), ""},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			s := store(t, tc.l, newRuntime())
			for _, k := range tc.initial {
				put(t, s, k, tc.data)
			}
			wantError(t, s.Put(tc.next, []byte(tc.nextData)), ErrCapacity)
			for _, k := range tc.initial {
				b, e := s.Get(k)
				if e != nil || string(b) != tc.data {
					t.Fatal("capacity rejection evicted payload")
				}
				wantError(t, s.Acknowledge(k), nil)
			}
			if len(tc.initial) > 0 {
				put(t, s, tc.next, tc.nextData)
			}
		})
	}
	// Exact byte limits admit and expiry frees capacity.
	r := newRuntime()
	s := store(t, Limits{8, 8, 8, 1, 1}, r)
	put(t, s, key(1, 1, 1), "12345678")
	r.advance(MaxRetention, true)
	put(t, s, key(2, 1, 1), "12345678")
}

func TestConfigurationAndClosed(t *testing.T) {
	for i := 0; i < 5; i++ {
		l := limits()
		fields := []*int{&l.MaxPayloadBytes, &l.MaxClientBytes, &l.MaxTotalBytes, &l.MaxClientEntries, &l.MaxTotalEntries}
		*fields[i] = 0
		_, e := New(l, MaxRetention, nil)
		wantError(t, e, ErrConfig)
		*fields[i] = -1
		_, e = New(l, MaxRetention, nil)
		wantError(t, e, ErrConfig)
	}
	for _, d := range []time.Duration{-1, 0, MaxRetention + 1} {
		_, e := New(limits(), d, nil)
		wantError(t, e, ErrConfig)
	}
	r := newRuntime()
	s := store(t, limits(), r)
	k := key(1, 1, 1)
	wantError(t, s.Put(Key{}, nil), ErrKey)
	_, e := s.Get(Key{})
	wantError(t, e, ErrKey)
	wantError(t, s.Acknowledge(Key{}), ErrKey)
	wantError(t, s.RevokeClient([32]byte{}), ErrKey)
	wantError(t, s.Detach(k.Client, [32]byte{}), ErrKey)
	put(t, s, k, "secret")
	owned := s.entries[k].bytes
	wantError(t, s.Close(), nil)
	wantError(t, s.Close(), nil)
	assertEmpty(t, s)
	if !bytes.Equal(owned, make([]byte, len(owned))) {
		t.Fatal("close did not clear buffer")
	}
	wantError(t, s.Put(k, nil), ErrClosed)
	_, e = s.Get(k)
	wantError(t, e, ErrClosed)
	wantError(t, s.Acknowledge(k), ErrClosed)
	wantError(t, s.RevokeClient(k.Client), ErrClosed)
	wantError(t, s.Detach(k.Client, k.Attachment), ErrClosed)
	r.advance(MaxRetention, true)
	assertEmpty(t, s)
}

func TestStaleCallback(t *testing.T) {
	r := newRuntime()
	s := store(t, limits(), r)
	k := key(1, 1, 1)
	put(t, s, k, "old")
	old := r.timers[0].f
	wantError(t, s.Acknowledge(k), nil)
	r.advance(30*time.Second, false)
	put(t, s, k, "new")
	r.advance(30*time.Second, false)
	old()
	b, e := s.Get(k)
	if e != nil || string(b) != "new" {
		t.Fatal("stale callback affected replacement")
	}
	r.advance(30*time.Second, true)
	assertEmpty(t, s)
	wantError(t, s.Close(), nil)
	old()
	assertEmpty(t, s)
}

func TestSafeDiagnostics(t *testing.T) {
	s := store(t, limits(), newRuntime())
	k := key(1, 1, 1)
	put(t, s, k, "SECRET!")
	for _, v := range []any{s, *s, k, &k} {
		for _, format := range []string{"%v", "%+v", "%#v", "%s", "%q"} {
			text := fmt.Sprintf(format, v)
			if strings.Contains(text, "SECRET") || !strings.Contains(text, "redacted") {
				t.Fatal("unsafe diagnostic formatting")
			}
		}
	}
	for _, e := range []error{ErrConfig, ErrKey, ErrClosed, ErrDuplicate, ErrCapacity, ErrUnavailable} {
		if strings.Contains(fmt.Sprintf("%+v", e), "SECRET") {
			t.Fatal("unsafe error")
		}
	}
}

func TestConcurrentLifecycle(t *testing.T) {
	r := newRuntime()
	s := store(t, limits(), r)
	var wg sync.WaitGroup
	for g := 0; g < 12; g++ {
		wg.Add(1)
		go func(g int) {
			defer wg.Done()
			for i := 0; i < 300; i++ {
				k := key(byte(g%3+1), byte(g%2+1), byte(i%8+1))
				switch (i + g) % 7 {
				case 0:
					_ = s.Put(k, []byte("secret"))
				case 1:
					b, _ := s.Get(k)
					if len(b) > 0 {
						b[0] = 'X'
					}
				case 2:
					_ = s.Acknowledge(k)
				case 3:
					_ = s.Detach(k.Client, k.Attachment)
				case 4:
					_ = s.RevokeClient(k.Client)
				case 5:
					r.advance(time.Second, true)
				case 6:
					if i > 250 {
						_ = s.Close()
					}
				}
			}
		}(g)
	}
	wg.Wait()
	_ = s.Close()
	assertEmpty(t, s)
}

func TestSystemRuntimeActiveCleanup(t *testing.T) {
	s, e := New(limits(), time.Millisecond, nil)
	if e != nil {
		t.Fatal(e)
	}
	defer s.Close()
	put(t, s, key(1, 1, 1), "secret")
	// Observe internal ownership only: no access-driven expiry can satisfy this.
	deadline := time.Now().Add(3 * time.Second)
	for time.Now().Before(deadline) {
		s.mu.Lock()
		empty := len(s.entries) == 0
		s.mu.Unlock()
		if empty {
			return
		}
		time.Sleep(time.Millisecond)
	}
	t.Fatal("system scheduler did not clean idle store")
}
