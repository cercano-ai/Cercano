package conversation

import (
	"context"
	"database/sql"
	"testing"
	"time"
)

// CancelAtCommitForTest calls cancel immediately before the nth commit made
// with the returned context. The commit itself is real.
func CancelAtCommitForTest(ctx context.Context, nth int, cancel func()) context.Context {
	n := 0
	return context.WithValue(ctx, mutationTxHooksKey{}, mutationTxHooks{commit: func(tx *sql.Tx) error {
		if n++; n == nth {
			cancel()
		}
		return tx.Commit()
	}})
}

// CancelNextTxWaitForTest occupies the store's only connection, waits until the
// next operation is queued for it, calls cancel, then frees the connection.
// The caller must ensure the next operation is the save under test.
func CancelNextTxWaitForTest(t *testing.T, ctx context.Context, store Store, cancel func()) (done <-chan struct{}) {
	db := store.(*sqliteStore).db
	finished := make(chan struct{})
	conn, err := db.Conn(ctx)
	if err != nil {
		t.Error(err)
		cancel()
		close(finished)
		return finished
	}
	before := db.Stats().WaitCount
	go func() {
		defer close(finished)
		defer conn.Close()
		defer cancel()
		for db.Stats().WaitCount == before {
			select {
			case <-ctx.Done():
				t.Error("save never waited for the connection")
				return
			case <-time.After(time.Millisecond):
			}
		}
	}()
	return finished
}
