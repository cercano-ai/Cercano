package agent

import (
	"bytes"
	"fmt"
	"unicode"

	"cercano/source/server/internal/llm"
)

// guardedStream stops a model reply that has fallen into a repetition loop.
//
// Recorded failure (2026-12-22, sub-agent 61f4e094, DeepSeek-V4-Flash at
// temperature 0): one reply repeated the same sentence pair 194 times until
// it reached the 8192-token output limit. The loop then asked the model to
// "continue exactly where your text stopped", which sent the repeated text
// back and bought a second full-length copy of it.
//
// The guard reads visible prose only (not tool-call arguments, not reasoning)
// and returns a typed ErrOutputRepetition as soon as the loop is certain. The
// caller then takes its normal stream-error path: the reply is not appended
// to history and no continuation is requested. The error is not retryable and
// not failoverable, because the request that produced the loop would be sent
// again unchanged.
type guardedStream struct {
	llm.StreamReader
	provider  string
	accepting bool
	prose     proseGuard
}

func (s *guardedStream) Next() (llm.StreamEvent, bool, error) {
	ev, ok, err := s.StreamReader.Next()
	if err != nil || !ok {
		return ev, ok, err
	}
	switch ev.Type {
	case llm.EventMessageStart:
		s.accepting = true
		s.prose = proseGuard{}
	case llm.EventMessageStop:
		s.accepting = false
	case llm.EventToolUseStart, llm.EventReasoning:
		s.prose = proseGuard{}
	case llm.EventTextDelta:
		if s.accepting && s.prose.feed(ev.TextDelta) {
			return llm.StreamEvent{Usage: ev.Usage}, false, &llm.Error{
				Provider: s.provider,
				Class:    llm.ErrOutputRepetition,
				Err:      fmt.Errorf("the model repeated the same passage at least %d times in one reply; generation was stopped and the reply was discarded as incomplete", copies),
			}
		}
	}
	return ev, ok, nil
}

// Detection rule: the newest text must be at least `copies` exact,
// back-to-back copies of one passage of 32 to maxPeriod bytes, covering at
// least 768 bytes. The check runs once per 64 bytes of prose, independent of
// provider chunk sizes, over a bounded lookback.
//
// A passage counts only when it reads as a sentence: it has a letter, sentence
// punctuation and at least five spaces, and none of the characters that mark
// tables, statements or structured data. Text inside ``` or ~~~ fences and
// four-space indented blocks is skipped. These limits keep legitimate
// repeated output (tables, generated code, data listings, separator lines)
// out of scope.
//
// Checked on 2026-12-22 against every stored assistant text block of 768
// bytes or more (15,272 blocks: main-chat turns and sub-agent replies). The
// rule matched seven distinct replies. Each is a real loop of 31 KB to 50 KB,
// from three models, with passages of 74 to 817 bytes. It stopped them 1.5 KB
// to 13 KB in. It matched no other reply. See
// docs/bugs/2026-12-22-summary-truncation-and-repetition-loop.md.
const (
	maxPeriod   = 1024
	copies      = 8
	windowBytes = maxPeriod * copies
)

// proseGuard holds the recent prose outside code fences. fence is the open
// fence character (0 when none); run and last count consecutive fence bytes.
type proseGuard struct {
	buf   []byte
	fence byte
	run   int
	last  byte
}

func (g *proseGuard) feed(text string) bool {
	for i := 0; i < len(text); i++ {
		c := text[i]
		if c == '`' || c == '~' {
			if c != g.last {
				g.run = 0
			}
			g.run++
			if g.run == 3 {
				if g.fence == 0 {
					g.fence = c
				} else if g.fence == c {
					g.fence = 0
				}
				g.buf = g.buf[:0]
			}
		} else {
			g.run = 0
		}
		g.last = c
		if g.fence != 0 {
			continue
		}
		g.buf = append(g.buf, c)
		if len(g.buf)%64 == 0 && len(g.buf) >= 768 && repeatedProse(g.buf) {
			return true
		}
		if len(g.buf) == 2*windowBytes {
			g.buf = g.buf[:copy(g.buf, g.buf[windowBytes:])]
		}
	}
	return false
}

// repeatedProse reports whether b ends in a sentence-like passage repeated
// `copies` times. Each candidate passage length is checked once.
func repeatedProse(b []byte) bool {
	n := len(b)
	for period := 32; period <= min(maxPeriod, n/copies); period++ {
		if b[n-1] != b[n-period-1] {
			continue
		}
		length := max(768, copies*period)
		if !bytes.Equal(b[n-length:n-period], b[n-length+period:]) {
			continue
		}
		unit := b[n-period:]
		// unit is the passage as it happens to be cut at this check, so a
		// multi-byte marker can straddle the cut. b[n-2*period:] holds two
		// copies and therefore every rotation of the passage.
		if bytes.ContainsAny(unit, "|{};") || bytes.Contains(b[n-2*period:], []byte("\n    ")) {
			continue
		}
		if bytes.ContainsAny(unit, ".!?。！？") && bytes.IndexFunc(unit, unicode.IsLetter) >= 0 && bytes.Count(unit, []byte(" ")) >= 5 {
			return true
		}
	}
	return false
}
