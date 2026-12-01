package conversation

import (
	"context"
	"database/sql"
	"errors"
	"testing"
)

func TestExactCompactionCheckpoint(t *testing.T) {
	base, _, s := ownershipFixture(t)
	owner := take(t, base, s, "c", "A")
	ctx := WithOwnership(base, owner)
	mustCoexist(t, s.EnsureConversation(ctx, "c", "", ""))
	candidate := Compaction{ConversationID: "c", FrozenThrough: 41, ConsolidatedJSON: `{"Goal":"partial"}`, SegmentSummariesJSON: `[]`, CompactedTokens: 12}
	lost := errors.New("acknowledgement lost")
	lostCtx := context.WithValue(ctx, mutationTxHooksKey{}, mutationTxHooks{commit: func(tx *sql.Tx) error {
		if err := tx.Commit(); err != nil {
			return err
		}
		return lost
	}})
	r := SaveOwnedCheckpoint(lostCtx, s, candidate, "A", owner.Epoch())
	if !errors.Is(r.Err, lost) || r.Evidence() != OutcomeCommitted {
		t.Fatalf("committed checkpoint lacks exact proof: %+v", r)
	}
}

func TestCheckpointVerificationRefusals(t *testing.T) {
	for _, mode := range []string{"prior-identical", "stale-owner", "changed-candidate", "missing", "unsupported", "invalid-schema", "joined"} {
		t.Run(mode, func(t *testing.T) {
			base, path, s := ownershipFixture(t)
			owner := take(t, base, s, "c", "A")
			ctx := WithOwnership(base, owner)
			mustCoexist(t, s.EnsureConversation(ctx, "c", "", ""))
			c := Compaction{ConversationID: "c", FrozenThrough: 3, SegmentSummariesJSON: "[]", ConsolidatedJSON: `{"Goal":"same"}`}
			// Seed even the prior identical write through the nonce-bearing path.
			mustCoexist(t, SaveOwnedCheckpoint(ctx, s, c, "A", owner.Epoch()).Err)
			other, err := sql.Open("sqlite", path)
			mustCoexist(t, err)
			defer other.Close()
			lost := errors.New("lost ack")
			independent := errors.New("independent")
			if mode == "unsupported" {
				c.ConsolidatedJSON = "[]"
			}
			ctx = context.WithValue(ctx, mutationTxHooksKey{}, mutationTxHooks{commit: func(tx *sql.Tx) error {
				if mode == "prior-identical" {
					mustCoexist(t, tx.Rollback())
					return lost
				}
				mustCoexist(t, tx.Commit())
				var err error
				switch mode {
				case "stale-owner":
					_, err = other.Exec(`UPDATE conversation_ownership SET epoch='new' WHERE conversation_id='c'`)
				case "changed-candidate":
					_, err = other.Exec(`UPDATE conversation_compaction SET compacted_tokens=42`)
				case "invalid-schema":
					_, err = other.Exec(`PRAGMA user_version=9876`)
				case "missing":
					_, err = other.Exec(`DELETE FROM conversation_compaction`)
				case "joined":
					return errors.Join(lost, independent)
				}
				mustCoexist(t, err)
				return lost
			}})
			r := SaveOwnedCheckpoint(ctx, s, c, "A", owner.Epoch())
			if !errors.Is(r.Err, lost) || r.Evidence() != OutcomeUnknown || (mode == "joined" && !errors.Is(r.Err, independent)) {
				t.Fatalf("unsafe verification: %+v", r)
			}
		})
	}
}

// Only visible to this package's external integration tests. The hook is local
// to one context and installed after fixture setup, not on the store.
func WithLostCheckpointAckForTest(ctx context.Context, after func(), lost error) context.Context {
	return context.WithValue(ctx, mutationTxHooksKey{}, mutationTxHooks{commit: func(tx *sql.Tx) error {
		if err := tx.Commit(); err != nil {
			return err
		}
		after()
		return lost
	}})
}
