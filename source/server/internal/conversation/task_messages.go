package conversation

import (
	"bytes"
	"context"
	"encoding/json"
	"slices"
	"strings"
	"unicode/utf8"
)

// TaskMessageStore exposes only a filtered view, never a resumable conversation.
type TaskMessageStore interface {
	RecentTaskMessages(ctx context.Context, parent, task, child string) (messages []SavedTaskMessage, truncated, found bool, err error)
}

type SavedTaskMessage struct{ Role, Text string }

const (
	taskMessageWindow      = 64
	taskMessageSourceBytes = 128 << 10
	taskMessageTextBytes   = 4 << 10
	oversizedTaskMessage   = "[Oversized saved message omitted]"
)

// taskTextTurn holds when a turn's block array has a plain text block with
// non-blank text: an object with exactly type and text keys. CASE keeps the
// JSON functions away from malformed content. decodeTaskBlock stays the
// authority for what is shown; this only selects candidate turns.
const taskTextTurn = `CASE WHEN json_valid(h.content_json) AND json_type(h.content_json)='array' THEN EXISTS(
 SELECT 1 FROM json_each(h.content_json) b WHERE b.type='object'
 AND json_type(b.value,'$.type')='text' AND json_extract(b.value,'$.type')='text'
 AND json_type(b.value,'$.text')='text' AND trim(json_extract(b.value,'$.text'),' '||char(9,10,13))<>''
 AND (SELECT count(*) FROM json_each(b.value))=2) ELSE 0 END`

func (s *sqliteStore) RecentTaskMessages(ctx context.Context, parent, task, child string) ([]SavedTaskMessage, bool, bool, error) {
	// Verify task membership and the stored child relationship in the same
	// statement as the history read. A left join distinguishes an authorized
	// child with no turns from an unknown or out-of-scope tuple.
	rows, err := s.db.QueryContext(ctx, taskObservationTree+`, authorized AS (
 SELECT t.child_id FROM tree t JOIN conversations c ON c.id=t.child_id AND c.parent_id=t.parent_id
 WHERE t.id=?2 AND t.child_id=?3 AND c.dismissed=0
 AND c.id<>?1 AND c.id IN (SELECT id FROM descendants) LIMIT 1
), recent AS (
 -- The window counts only turns that can show text, so tool-only turns
 -- (including oversized image results) never consume it or become rows.
 SELECT h.rowid AS turn_rowid, h.created_at
 FROM authorized a CROSS JOIN turns h ON h.conversation_id=a.child_id
 WHERE h.role IN ('user','assistant') AND `+taskTextTurn+`
 ORDER BY h.created_at DESC, h.rowid DESC LIMIT ?5
)
 SELECT COALESCE(h.role,''),
        CASE WHEN length(CAST(h.content_json AS BLOB))<=?4 THEN h.content_json ELSE '' END,
        COALESCE(length(CAST(h.content_json AS BLOB))>?4,0)
 FROM authorized a LEFT JOIN recent r ON true LEFT JOIN turns h ON h.rowid=r.turn_rowid
 ORDER BY r.created_at DESC, r.turn_rowid DESC`,
		parent, task, child, taskMessageSourceBytes, taskMessageWindow+1)
	if err != nil {
		return nil, false, false, err
	}
	defer rows.Close()

	var messages []SavedTaskMessage
	var truncated, found bool
	for i := 0; rows.Next(); i++ {
		found = true
		if i == taskMessageWindow {
			truncated = true
			break
		}
		var role, blocks string
		var oversized bool
		if err := rows.Scan(&role, &blocks, &oversized); err != nil {
			return nil, false, false, err
		}
		if role != "user" && role != "assistant" {
			continue
		}
		if oversized {
			messages = append(messages, SavedTaskMessage{role, oversizedTaskMessage})
			truncated = true
			continue
		}
		text, clipped := filterTaskMessage(role, blocks)
		truncated = truncated || clipped
		if text != "" {
			messages = append(messages, SavedTaskMessage{role, text})
		}
	}
	slices.Reverse(messages)
	return messages, truncated, found, rows.Err()
}

func filterTaskMessage(role, blocks string) (string, bool) {
	// Never use the flattened content column: older writers may have put
	// tool output or other internal content there.
	var raw []json.RawMessage
	if err := json.Unmarshal([]byte(blocks), &raw); err != nil {
		return "", false
	}
	var out strings.Builder
	for _, block := range raw {
		text := taskBlockText(block)
		if strings.TrimSpace(text) == "" {
			continue
		}
		if out.Len() != 0 {
			text = "\n" + text
		}
		if remaining := taskMessageTextBytes - out.Len(); len(text) > remaining {
			for remaining > 0 && !utf8.RuneStart(text[remaining]) {
				remaining--
			}
			out.WriteString(text[:remaining])
			return out.String(), true
		}
		out.WriteString(text)
	}
	return out.String(), false
}

// taskBlockText shows only plain text. Tool calls, tool results, images and
// every other block are omitted without a generated placeholder.
func taskBlockText(raw json.RawMessage) string {
	if kind, text := decodeTaskBlock(raw); kind == "text" {
		return text
	}
	return ""
}

// decodeTaskBlock returns a block's type, and its text only for a plain text
// block. The type is empty when the block is malformed or ambiguous.
func decodeTaskBlock(raw json.RawMessage) (typ, value string) {
	if len(raw) == 0 || raw[0] != '{' {
		return "", ""
	}
	d := json.NewDecoder(bytes.NewReader(raw))
	_, _ = d.Token() // raw is a valid JSON object from the enclosing array.
	var kind, text json.RawMessage
	plain := true
	for d.More() {
		key, err := d.Token()
		if err != nil {
			return "", ""
		}
		var value json.RawMessage
		if err := d.Decode(&value); err != nil {
			return "", ""
		}
		switch key {
		case "type":
			if kind != nil {
				return "", ""
			}
			kind = value
		case "text":
			plain = plain && text == nil
			text = value
		default:
			plain = false
		}
	}
	if json.Unmarshal(kind, &typ) != nil {
		return "", ""
	}
	// A text block has only exact type/text keys. Mixed or ambiguous
	// blocks never participate in the projection.
	if typ == "text" && (!plain || json.Unmarshal(text, &value) != nil) {
		return typ, ""
	}
	return typ, value
}

var _ TaskMessageStore = (*sqliteStore)(nil)
