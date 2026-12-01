package conversation

import (
	"context"
	"crypto/rand"
	"database/sql"
	"encoding/hex"
	"encoding/json"
	"errors"
	"strings"
	"time"
)

// SaveOwnedCheckpoint never unwraps a store adapter: its returned error could
// cover work beyond the SQLite save. Only the authoritative store can prove it.
func SaveOwnedCheckpoint(ctx context.Context, store interface {
	SaveCompaction(context.Context, Compaction) error
}, c Compaction, host, epoch string) StorageResult {
	s, ok := store.(*sqliteStore)
	if !ok || s.coexistencePath == "" {
		return NewStorageResult(OutcomeUnknown, store.SaveCompaction(ctx, c))
	}
	var owner *Ownership
	caps, _ := ctx.Value(ownershipContextKey{}).([]*Ownership)
	for _, o := range caps {
		if o != nil && o.store == s && o.conversation == c.ConversationID && o.owner == host && o.epoch == epoch && o.usable.Load() {
			owner = o
			break
		}
	}
	if owner == nil {
		return notEntered(errors.New("missing exact compaction ownership"))
	}
	// StructuredSummary readers ignore unknown object fields. Leave legacy or
	// unrecognized payloads alone; they cannot prove a lost acknowledgement.
	const key = "_cercano_checkpoint_v1"
	var fields map[string]json.RawMessage
	if json.Unmarshal([]byte(c.ConsolidatedJSON), &fields) != nil || fields == nil || fields[key] != nil {
		return s.SaveCompactionResult(ctx, c)
	}
	var nonce [16]byte
	if _, err := rand.Read(nonce[:]); err != nil {
		return notEntered(err)
	}
	marker, err := json.Marshal([4]string{c.ConversationID, host, epoch, hex.EncodeToString(nonce[:])})
	if err != nil {
		return notEntered(err)
	}
	// Insert without re-encoding the candidate's existing object members.
	tail := strings.TrimSpace(c.ConsolidatedJSON)[1:]
	separator := ""
	if len(fields) != 0 {
		separator = ","
	}
	c.ConsolidatedJSON = `{"` + key + `":` + string(marker) + separator + tail
	r := s.SaveCompactionResult(ctx, c) // synchronous, including transaction cleanup
	if r.Evidence() != OutcomeUnknown || r.Err == nil {
		return r
	}
	mutation, ok := r.Err.(*MutationError)
	if !ok {
		return r
	}
	// Do not reinterpret composite errors (including a wrapped join).
	switch mutation.Err.(type) {
	case interface{ Unwrap() []error }, interface{ Unwrap() error }:
		return r
	}
	if s.verifyCheckpoint(ctx, c, owner) {
		return NewStorageResult(OutcomeCommitted, r.Err)
	}
	return r
}

func (s *sqliteStore) verifyCheckpoint(parent context.Context, c Compaction, o *Ownership) bool {
	ctx, cancel := context.WithTimeout(context.WithoutCancel(parent), 250*time.Millisecond)
	defer cancel()
	// A cancelled database/sql transaction can still be rolling back on its
	// connection. Check out the sole writer-pool slot before independent I/O.
	if s.db.Stats().MaxOpenConnections != 1 {
		return false
	}
	conn, err := s.db.Conn(ctx)
	if err != nil {
		return false
	}
	if err := conn.Close(); err != nil {
		return false
	}
	db, err := openPreflightCoexistenceDB(s.coexistencePath)
	if err != nil {
		return false
	}
	defer db.Close()
	tx, err := db.BeginTx(ctx, &sql.TxOptions{ReadOnly: true})
	if err != nil {
		return false
	}
	defer tx.Rollback()
	if err := validateCoexistenceSnapshot(ctx, tx, s.coexistenceDeclaration); err != nil {
		return false
	}
	var found int
	err = tx.QueryRowContext(ctx, `SELECT 1 FROM conversation_compaction c JOIN conversation_ownership o USING(conversation_id)
 WHERE c.conversation_id=? AND o.owner=? AND o.epoch=? AND o.state='owned'
 AND c.frozen_through=? AND c.segment_summaries=? AND c.consolidated=? AND c.compacted_tokens=?`, c.ConversationID, o.owner, o.epoch, c.FrozenThrough, c.SegmentSummariesJSON, c.ConsolidatedJSON, c.CompactedTokens).Scan(&found)
	return err == nil && found == 1 && tx.Commit() == nil && ctx.Err() == nil && o.usable.Load()
}
