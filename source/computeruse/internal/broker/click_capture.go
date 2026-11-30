package broker

import (
	"context"
	"crypto/sha256"
	"fmt"
	"io"
	"strings"
	"time"
	"unicode/utf8"

	"cercano/source/computeruse/payloads"
)

const maxClickCaptureAge = 20 * time.Second

// clickCapture identifies a screenshot in a trusted publication. Matching it
// binds an attempt to the same captured session, window and image dimensions;
// it is not proof that the session or target is current or actionable.
type clickCapture struct {
	id, session     string
	process, window int64
	width, height   int64
}

func (clickCapture) Format(s fmt.State, _ rune) {
	_, _ = io.WriteString(s, "broker.clickCapture{redacted}")
}

type liveClickCapture struct {
	capture    clickCapture
	attachment *Attachment
	deadline   time.Time
	timer      payloads.Timer
}

func (liveClickCapture) Format(s fmt.State, _ rune) {
	_, _ = io.WriteString(s, "broker.liveClickCapture{redacted}")
}

func (m clickCapture) valid(maxBytes int) bool {
	validLabel := func(s string) bool {
		return len(s) <= maxBytes && utf8.ValidString(s) && strings.TrimSpace(s) != ""
	}
	return validLabel(m.id) && validLabel(m.session) && m.process > 0 && m.window > 0 && m.width > 0 && m.height > 0
}

// registerClickCaptureLocked is only for the trusted producer of a current
// screenshot, never for click requests or replayed results. The caller must
// hold mu and serialize publication with authority changes. It supplies the
// unique ID as originally published (not a caller-selected alias), the start
// sampled from c.runtime.Now() when the fresh screenshot request began (not at
// completion, publication or approval), and an independently established
// deadline. The earlier of that deadline and start + maxClickCaptureAge wins.
func (c *Core) registerClickCaptureLocked(a *Attachment, m clickCapture, startedAt, deadline time.Time) error {
	if c.draining {
		return ErrDraining
	}
	if !c.active(a) {
		return ErrDenied
	}
	if c.limits.ClickCaptures == 0 {
		return ErrUnavailable
	}
	now := c.runtime.Now()
	if !m.valid(c.limits.ClickCaptureLabelBytes) || startedAt.IsZero() || startedAt.After(now) || deadline.IsZero() {
		return ErrInvalid
	}
	if ageLimit := startedAt.Add(maxClickCaptureAge); ageLimit.Before(deadline) {
		deadline = ageLimit
	}
	if !now.Before(deadline) {
		return ErrInvalid
	}
	key := sha256.Sum256([]byte(m.id))
	if _, exists := c.clickCaptures[key]; exists {
		return ErrDenied
	}
	if len(c.clickCaptures) >= c.limits.ClickCaptures {
		return ErrCapacity
	}
	// Do not retain potentially much larger backing allocations from substrings.
	m.id, m.session = strings.Clone(m.id), strings.Clone(m.session)
	live := &liveClickCapture{capture: m, attachment: a, deadline: deadline}
	if c.clickCaptures == nil {
		c.clickCaptures = make(map[[32]byte]*liveClickCapture)
	}
	c.clickCaptures[key] = live
	c.scheduleClickCaptureLocked(key, live)
	return nil
}

func (c *Core) scheduleClickCaptureLocked(key [32]byte, live *liveClickCapture) {
	live.timer = c.runtime.AfterFunc(live.deadline.Sub(c.runtime.Now()), func() {
		c.mu.Lock()
		defer c.mu.Unlock()
		// Capture only the key, not the live details. No replacement is possible.
		if current := c.clickCaptures[key]; current != nil {
			if c.runtime.Now().Before(current.deadline) {
				c.scheduleClickCaptureLocked(key, current)
			} else {
				c.retireClickCaptureLocked(key, current)
			}
		}
	})
}

func (c *Core) retireClickCaptureLocked(key [32]byte, live *liveClickCapture) {
	c.clickCaptures[key] = nil // Keep the ID fence irrespective of outcome or expiry.
	live.timer.Stop()
}

// consumeClickCaptureLocked is an unexported, irreversible admission primitive,
// not permission to dispatch. A future click admission must hold mu, complete
// authorization/lease/target checks and replay/capacity checks first, and commit
// the operation's dispatch transition and in-flight accounting in the SAME
// critical section without a subsequent fallible step. now is the common
// admission-time sample, taken under mu after reading trusted snapshots.
func (c *Core) consumeClickCaptureLocked(ctx context.Context, a *Attachment, m clickCapture, now time.Time) error {
	if c.draining {
		return ErrDraining
	}
	if !c.active(a) || !m.valid(c.limits.ClickCaptureLabelBytes) {
		return ErrDenied
	}
	key := sha256.Sum256([]byte(m.id))
	live := c.clickCaptures[key]
	if live == nil || live.attachment != a || live.capture != m {
		return ErrDenied
	}
	// Enforce expiry even when the cleanup timer is delayed.
	if !now.Before(live.deadline) {
		c.retireClickCaptureLocked(key, live)
		return ErrDenied
	}
	// The final cancellation sample under mu orders cancellation against
	// admission. Cancellation observed here leaves the live capture intact;
	// cancellation after successful admission never restores the fence.
	if err := ctx.Err(); err != nil {
		return err
	}
	c.retireClickCaptureLocked(key, live)
	return nil
}
