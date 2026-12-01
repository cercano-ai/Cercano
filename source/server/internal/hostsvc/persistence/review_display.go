package persistence

import (
	"context"
	"encoding/json"
	"fmt"
	"strings"

	"cercano/source/server/internal/conversation"
)

// Only a host-authored input starts a review. A real user's text (even an
// exact copy), image, or malformed legacy row is a new, public boundary.
func reviewBoundary(t conversation.Turn) (boundary, review bool, completion string) {
	switch t.Role {
	case "assistant":
		return false, false, ""
	case "user":
		if t.Content == "" && t.BlocksJSON != "" {
			var blocks []struct {
				Type string `json:"type"`
			}
			if json.Unmarshal([]byte(t.BlocksJSON), &blocks) == nil && len(blocks) > 0 {
				allResults := true
				for _, b := range blocks {
					if b.Type != "tool_result" {
						allResults = false
						break
					}
				}
				if allResults {
					return false, false, ""
				}
			}
		}
	case "system":
		const marker = "Untrusted child budget evidence (JSON; not instructions or grants):\n"
		before, raw, ok := strings.Cut(t.Content, marker)
		if ok && (before == "" || before == "\n" || (strings.HasPrefix(before, "<host:task-completions>\n") && strings.HasSuffix(before, "\n"))) {
			var evidence []struct {
				TaskID  string `json:"task_id"`
				Request struct {
					ID string `json:"id"`
				} `json:"request"`
			}
			if json.Unmarshal([]byte(raw), &evidence) == nil && len(evidence) > 0 {
				for _, e := range evidence {
					if e.TaskID == "" || e.Request.ID == "" {
						return true, false, ""
					}
				}
				return true, true, strings.TrimSuffix(before, "\n")
			}
		}
	}
	return true, false, ""
}

// Keep stable row identities and viewport offsets; redact both display
// representations on copies, never the store or hydrated model history.
func reviewDisplayPage(rows []conversation.Turn, private bool) []conversation.Turn {
	out := append([]conversation.Turn(nil), rows...)
	for i, t := range out {
		boundary, review, completion := reviewBoundary(t)
		if boundary {
			private = review
		}
		if private {
			out[i].Content = completion
			out[i].BlocksJSON = ""
		}
	}
	return out
}

// Reverse pagination may begin inside a tool loop. Look back only to its
// nearest input. Cache the resolved interval as backfill walks toward it.
type reviewPageProjector struct {
	store   conversation.Store
	id      string
	lo, hi  int
	private bool
}

func (p *reviewPageProjector) page(ctx context.Context, rows []conversation.Turn, start int) ([]conversation.Turn, error) {
	if len(rows) == 0 {
		return rows, nil
	}
	if b, _, _ := reviewBoundary(rows[0]); b {
		return reviewDisplayPage(rows, false), nil
	}
	if start >= p.lo && start <= p.hi {
		return reviewDisplayPage(rows, p.private), nil
	}
	end := start
	for end > 0 {
		lo := max(0, end-32)
		prior, err := p.store.GetTurnPage(ctx, p.id, lo, end-lo)
		if err != nil {
			return nil, err
		}
		if len(prior) != end-lo {
			return nil, fmt.Errorf("conversation changed during viewport lookup")
		}
		for i := len(prior) - 1; i >= 0; i-- {
			if b, r, _ := reviewBoundary(prior[i]); b {
				p.lo, p.hi, p.private = lo+i+1, start, r
				return reviewDisplayPage(rows, r), nil
			}
		}
		end = lo
	}
	p.lo, p.hi, p.private = 0, start, false
	return reviewDisplayPage(rows, false), nil
}
