// Package payloads provides bounded, process-local sensitive payload retention.
// It provides neither authentication nor operation deduplication authority.
package payloads

import (
	"errors"
	"fmt"
	"io"
	"sync"
	"time"
)

const MaxRetention = 60 * time.Second

var (
	ErrConfig      = errors.New("payloads: invalid configuration")
	ErrKey         = errors.New("payloads: invalid key")
	ErrClosed      = errors.New("payloads: closed")
	ErrDuplicate   = errors.New("payloads: duplicate")
	ErrCapacity    = errors.New("payloads: capacity exhausted")
	ErrUnavailable = errors.New("payloads: unavailable")
)

// Key contains fixed-size opaque identifiers supplied by a trusted caller.
// All fields must be nonzero. They are not credentials or validated identities.
type Key struct{ Client, Attachment, Operation [32]byte }

func (Key) Format(s fmt.State, _ rune) { _, _ = io.WriteString(s, "payloads.Key{redacted}") }

// Limits must all be explicitly positive. No production quotas are implied.
// Bytes count owned payload lengths, not Go allocator/map/timer overhead.
type Limits struct {
	MaxPayloadBytes  int
	MaxClientBytes   int
	MaxTotalBytes    int
	MaxClientEntries int
	MaxTotalEntries  int
}

// Timer.Stop must be nonblocking; it need not wait for an executing callback.
type Timer interface{ Stop() bool }

// Runtime is a trusted clock/scheduler pair. Now must be nondecreasing and use
// the same time base as AfterFunc. AfterFunc must schedule active cleanup even
// with no API traffic, never call f inline, and return a nonnil Timer. Runtime
// methods must be concurrency-safe and must not reenter Store methods.
// Nil selects Go's monotonic clock and time.AfterFunc.
type Runtime interface {
	Now() time.Time
	AfterFunc(time.Duration, func()) Timer
}

type systemRuntime struct{}

func (systemRuntime) Now() time.Time                            { return time.Now() }
func (systemRuntime) AfterFunc(d time.Duration, f func()) Timer { return time.AfterFunc(d, f) }

type entry struct {
	bytes   []byte
	expires time.Time
}
type usage struct{ bytes, entries int }
type generation struct{ marker byte }

// Store must be constructed with New and must not be copied. All operations are
// serialized. A successful Get returns a caller-owned copy, outside deletion
// control. Call Close to release all owned buffers and stop scheduled cleanup.
type Store struct{ *state }

// Keeping the lock/data behind a pointer also permits value-safe redacted formatting.
type state struct {
	mu         sync.Mutex
	limits     Limits
	retention  time.Duration
	runtime    Runtime
	entries    map[Key]entry
	clients    map[[32]byte]usage
	bytes      int
	closed     bool
	timer      Timer
	generation *generation
}

func (Store) Format(s fmt.State, _ rune) { _, _ = io.WriteString(s, "payloads.Store{redacted}") }

func New(l Limits, retention time.Duration, runtime Runtime) (*Store, error) {
	if l.MaxPayloadBytes <= 0 || l.MaxClientBytes <= 0 || l.MaxTotalBytes <= 0 || l.MaxClientEntries <= 0 || l.MaxTotalEntries <= 0 || retention <= 0 || retention > MaxRetention {
		return nil, ErrConfig
	}
	if runtime == nil {
		runtime = systemRuntime{}
	}
	return &Store{&state{limits: l, retention: retention, runtime: runtime, entries: make(map[Key]entry), clients: make(map[[32]byte]usage)}}, nil
}

func valid(k Key) bool {
	var zero [32]byte
	return k.Client != zero && k.Attachment != zero && k.Operation != zero
}

// Put copies bytes; the caller must not mutate the input concurrently with Put.
// A live duplicate never overwrites or refreshes the prior payload. Once released,
// a key may be inserted again: this cache is not a replay fence.
func (s *Store) Put(k Key, payload []byte) error {
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.closed {
		return ErrClosed
	}
	if !valid(k) {
		return ErrKey
	}
	now := s.runtime.Now()
	s.expire(now)
	if _, ok := s.entries[k]; ok {
		return ErrDuplicate
	}
	u := s.clients[k.Client]
	n := len(payload)
	if n > s.limits.MaxPayloadBytes || n > s.limits.MaxClientBytes-u.bytes || n > s.limits.MaxTotalBytes-s.bytes || u.entries >= s.limits.MaxClientEntries || len(s.entries) >= s.limits.MaxTotalEntries {
		return ErrCapacity
	}
	owned := make([]byte, n)
	copy(owned, payload)
	s.entries[k] = entry{owned, now.Add(s.retention)}
	s.bytes += n
	u.bytes += n
	u.entries++
	s.clients[k.Client] = u
	s.schedule()
	return nil
}

// Get linearizes at its clock check under the lock. At or after the deadline
// it denies access; it never recaptures, refreshes, or extends retention.
func (s *Store) Get(k Key) ([]byte, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.closed {
		return nil, ErrClosed
	}
	if !valid(k) {
		return nil, ErrKey
	}
	s.expire(s.runtime.Now())
	e, ok := s.entries[k]
	if !ok {
		return nil, ErrUnavailable
	}
	result := make([]byte, len(e.bytes))
	copy(result, e.bytes)
	return result, nil
}

// Acknowledge idempotently releases only the exact caller-scoped payload.
func (s *Store) Acknowledge(k Key) error {
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.closed {
		return ErrClosed
	}
	if !valid(k) {
		return ErrKey
	}
	s.remove(k)
	s.schedule()
	return nil
}

// RevokeClient releases payloads only. The caller must separately prevent new
// insertions/dispatch and maintain revocation and duplicate-prevention authority.
func (s *Store) RevokeClient(client [32]byte) error { return s.release(client, nil) }

// Detach releases this client's attachment payloads only, not other attachments.
// It does not prohibit future insertions or establish attachment authority.
func (s *Store) Detach(client, attachment [32]byte) error { return s.release(client, &attachment) }

func (s *Store) release(client [32]byte, attachment *[32]byte) error {
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.closed {
		return ErrClosed
	}
	var zero [32]byte
	if client == zero || (attachment != nil && *attachment == zero) {
		return ErrKey
	}
	for k := range s.entries {
		if k.Client == client && (attachment == nil || k.Attachment == *attachment) {
			s.remove(k)
		}
	}
	s.schedule()
	return nil
}

// Close is idempotent. Concurrent/queued callbacks become harmless; it does not
// wait for runtime callback completion. Owned buffers are cleared before return.
func (s *Store) Close() error {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.closed = true
	if s.timer != nil {
		s.timer.Stop()
		s.timer = nil
	}
	s.generation = nil
	for k := range s.entries {
		s.remove(k)
	}
	return nil
}

func (s *Store) remove(k Key) {
	e, ok := s.entries[k]
	if !ok {
		return
	}
	n := len(e.bytes)
	clear(e.bytes)
	delete(s.entries, k)
	s.bytes -= n
	u := s.clients[k.Client]
	u.bytes -= n
	u.entries--
	if u.entries == 0 {
		delete(s.clients, k.Client)
	} else {
		s.clients[k.Client] = u
	}
}
func (s *Store) expire(now time.Time) {
	for k, e := range s.entries {
		if !now.Before(e.expires) {
			s.remove(k)
		}
	}
}

// One timer per store, not per payload. The closure captures only the store and
// a generation token, never a payload slice, entry, or caller key. Stale callbacks
// cannot remove a newly inserted value or disturb a replacement timer.
func (s *Store) schedule() {
	if s.timer != nil {
		s.timer.Stop()
		s.timer = nil
	}
	s.generation = nil
	if s.closed || len(s.entries) == 0 {
		return
	}
	var earliest time.Time
	for _, e := range s.entries {
		if earliest.IsZero() || e.expires.Before(earliest) {
			earliest = e.expires
		}
	}
	g := &generation{}
	s.generation = g
	d := earliest.Sub(s.runtime.Now())
	if d < 0 {
		d = 0
	}
	s.timer = s.runtime.AfterFunc(d, func() {
		s.mu.Lock()
		defer s.mu.Unlock()
		if s.closed || s.generation != g {
			return
		}
		s.expire(s.runtime.Now())
		s.schedule()
	})
}
