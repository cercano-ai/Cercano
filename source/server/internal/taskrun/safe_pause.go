package taskrun

import (
	"context"
	"crypto/rand"
	"encoding/hex"
	"encoding/json"
	"fmt"

	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/dispatch"
)

// SafePause is an internal persistence envelope, not a model/public schema.
// Checkpoint must come from agent.EncodeLoopCheckpoint at a drained safe point.
// Owner fences subsequent commits; it is not an authorization credential.
type SafePause struct {
	Version    int                           `json:"version"`
	Checkpoint []byte                        `json:"checkpoint"`
	Ledger     BudgetLedger                  `json:"ledger"`
	Owner      string                        `json:"owner"`
	Execution  *dispatch.ExecutionDescriptor `json:"execution,omitempty"`
}

func DecodeSafePause(raw json.RawMessage) (SafePause, error) {
	var p SafePause
	if err := json.Unmarshal(raw, &p); err != nil {
		return p, err
	}
	if p.Version != 1 || len(p.Checkpoint) == 0 {
		return p, fmt.Errorf("invalid safe pause version or checkpoint")
	}
	return p, p.Ledger.Validate()
}

// CommitBudgetPause requires exact cumulative accounting from the same loop.
// It does not create a request or reset a ledger. expected is nil initially,
// then the exact envelope returned by the previous successful claim.
func CommitBudgetPause(ctx context.Context, store conversation.SafePauseStore, parent, id string, expected json.RawMessage, checkpoint []byte, ledger BudgetLedger, partial json.RawMessage, descriptors ...*dispatch.ExecutionDescriptor) (bool, error) {
	if err := ledger.Validate(); err != nil {
		return false, err
	}
	if ledger.Pending == nil || ledger.Terminal != "" || len(checkpoint) == 0 {
		return false, fmt.Errorf("safe pause requires checkpoint and pending request")
	}
	owner := ""
	if len(expected) > 0 {
		old, err := DecodeSafePause(expected)
		if err != nil {
			return false, err
		}
		if old.Owner == "" || old.Ledger.Pending != nil || ledger.Usage.Iterations < old.Ledger.Usage.Iterations || ledger.Usage.Tokens < old.Ledger.Usage.Tokens || ledger.Original != old.Ledger.Original || ledger.Ceiling != old.Ledger.Ceiling || ledger.Allowed != old.Ledger.Allowed || ledger.Sequence <= old.Ledger.Sequence {
			return false, fmt.Errorf("invalid continuation accounting")
		}
		owner = old.Owner
	}
	var descriptor *dispatch.ExecutionDescriptor
	if len(descriptors) > 0 {
		descriptor = descriptors[0]
	}
	if descriptor != nil {
		if err := descriptor.Validate(); err != nil {
			return false, err
		}
	}
	next, err := json.Marshal(SafePause{Version: 1, Checkpoint: checkpoint, Ledger: ledger, Owner: owner, Execution: descriptor})
	if err != nil {
		return false, err
	}
	return store.CommitSafePause(ctx, parent, id, expected, next, partial)
}

// ClaimBudgetPause is for an already authenticated host reviewer ONLY. IDs are
// not credentials. It persists approval and consumes ownership atomically before
// returning anything executable. Losing/duplicate callers receive no checkpoint.
// A crash after this commit is interrupted, never replayed, even if no tool ran.
func ClaimBudgetPause(ctx context.Context, store conversation.SafePauseStore, parent, id, request string) (SafePause, json.RawMessage, bool, error) {
	raw, err := store.LoadSafePause(ctx, parent, id)
	if err != nil {
		return SafePause{}, nil, false, err
	}
	p, err := DecodeSafePause(raw)
	if err != nil {
		return SafePause{}, nil, false, err
	}
	// Ledger decisions retain idempotent receipts, but an old receipt must
	// never authorize ownership of a subsequent pause's checkpoint.
	if p.Ledger.Pending == nil || p.Ledger.Pending.ID != request {
		return SafePause{}, nil, false, ErrBudgetRequest
	}
	if _, err = p.Ledger.Decide(request, true); err != nil {
		return SafePause{}, nil, false, err
	}
	var nonce [16]byte
	if _, err = rand.Read(nonce[:]); err != nil {
		return SafePause{}, nil, false, err
	}
	p.Owner = hex.EncodeToString(nonce[:])
	next, err := json.Marshal(p)
	if err != nil {
		return SafePause{}, nil, false, err
	}
	ok, err := store.ClaimSafePause(ctx, parent, id, raw, next)
	if !ok || err != nil {
		return SafePause{}, nil, false, err
	}
	return p, next, true, nil
}
