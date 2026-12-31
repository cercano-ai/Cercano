package conversation

import (
	"context"
	"database/sql"
	"errors"
	"fmt"
	"os"
	"sync"
	"sync/atomic"
)

// OwnershipConflict identifies expected contention or a row requiring explicit
// transfer/recovery. Other acquisition errors must not initiate recovery discovery.
type OwnershipConflict struct{ Cause error }

func (e *OwnershipConflict) Error() string { return e.Cause.Error() }
func (e *OwnershipConflict) Unwrap() error { return e.Cause }

const ownershipSchema = `CREATE TABLE conversation_ownership (
 conversation_id TEXT PRIMARY KEY, owner TEXT NOT NULL, epoch TEXT NOT NULL,
 state TEXT NOT NULL CHECK(state IN ('owned','released','reserved')),
 destination TEXT NOT NULL DEFAULT '', handover TEXT NOT NULL DEFAULT ''
); CREATE TABLE conversation_handovers (handover TEXT PRIMARY KEY, conversation_id TEXT NOT NULL, destination TEXT NOT NULL, epoch TEXT NOT NULL);`

// Ownership is an explicit, store-bound capability, not a process-global owner.
// Acquire before creating a conversation. Keep it for the retained session.
// Callers must drain work before Release or Handover; this layer does not do so.
// Store.Close does not release capabilities: explicitly Release or Close them.
type Ownership struct {
	mu                         sync.Mutex
	store                      *sqliteStore
	conversation, owner, epoch string
	usable                     atomic.Bool
	lock                       *os.File
	recoveryLocks              []*os.File
}

func (o *Ownership) ConversationID() string { return o.conversation }
func (o *Ownership) HostInstance() string   { return o.owner }
func (o *Ownership) Epoch() string          { return o.epoch }

// UsableFor reports local capability usability, not durable ownership or admission.
func (o *Ownership) UsableFor(store Store) bool {
	return o != nil && o.store == store && o.usable.Load()
}

type ownershipContextKey struct{}

// WithOwnership supplies the complete capability set for a short store call.
// Child creation and rollover require both the new ID and parent/precursor.
// Global pruning requires capabilities for every affected conversation; a missing
// capability rolls back the entire statement, never partially pruning siblings.
func WithOwnership(ctx context.Context, owners ...*Ownership) context.Context {
	return context.WithValue(ctx, ownershipContextKey{}, append([]*Ownership(nil), owners...))
}

func ownershipStore(store Store) (*sqliteStore, error) {
	s, ok := store.(*sqliteStore)
	if !ok || s.coexistencePath == "" {
		return nil, fmt.Errorf("ownership requires OpenCoexistence")
	}
	return s, nil
}

// AcquireOwnership explicitly acquires a new or cleanly released record. An
// available lock never authorizes recovery of an owned or reserved record.
func AcquireOwnership(ctx context.Context, store Store, conversationID, hostInstance string) (*Ownership, error) {
	return acquireOwnership(ctx, store, conversationID, hostInstance, "")
}

// ClaimHandover consumes only the exact destination instance and handover ID.
// A completed claim is not reacquired: callers retain its capability and may use
// HandoverResult to resolve retries without allocating a second epoch.
func ClaimHandover(ctx context.Context, store Store, conversationID, hostInstance, handoverID string) (*Ownership, error) {
	if handoverID == "" {
		return nil, fmt.Errorf("handover ID required")
	}
	epoch, err := HandoverResult(ctx, store, conversationID, hostInstance, handoverID)
	if err == nil {
		return nil, &HandoverAlreadyClaimed{Epoch: epoch}
	}
	if !errors.Is(err, sql.ErrNoRows) {
		return nil, err
	}
	return acquireOwnership(ctx, store, conversationID, hostInstance, handoverID)
}

// ClaimHandoverFrom consumes a reservation only when its durable original
// source matches. Completed rows omit source provenance, so this API never
// infers it from a historical receipt; callers must retain verified authority.
func ClaimHandoverFrom(ctx context.Context, store Store, id, host, handover, sourceHost, sourceEpoch string) (*Ownership, error) {
	if handover == "" || sourceHost == "" || sourceEpoch == "" {
		return nil, fmt.Errorf("exact handover source required")
	}
	return acquireOwnershipFrom(ctx, store, id, host, handover, sourceHost, sourceEpoch)
}

func acquireOwnership(ctx context.Context, store Store, id, host, handover string) (*Ownership, error) {
	return acquireOwnershipFrom(ctx, store, id, host, handover, "", "")
}

// ErrConversationNotFresh: AcquireFreshOwnership found an existing chat row or
// any ownership record (owned, reserved or released) for the ID. Nothing changed.
var ErrConversationNotFresh = errors.New("conversation id already exists")

// AcquireFreshOwnership acquires only a genuinely new ID: no conversation row
// and no ownership record of any state, checked in the acquiring transaction.
// It never acquires, recovers or re-owns an existing chat.
func AcquireFreshOwnership(ctx context.Context, store Store, conversationID, hostInstance string) (*Ownership, error) {
	return acquireOwnershipChecked(ctx, store, conversationID, hostInstance, "", "", "", true)
}

// AbandonFresh undoes a fresh acquisition whose initialization was proven not
// to have written: it deletes the exact owned record only while no
// conversation row exists, then unlocks. Any failure retains the lock and the
// capability stays unusable; callers must then treat the record as unresolved.
func (o *Ownership) AbandonFresh(ctx context.Context) error {
	o.mu.Lock()
	defer o.mu.Unlock()
	if o.lock == nil {
		return fmt.Errorf("ownership capability is closed")
	}
	o.usable.Store(false)
	tx, err := o.store.beginWrite(ctx, nil)
	if err != nil {
		return err
	}
	defer tx.Rollback()
	if err = o.store.checkOwnershipContract(ctx, tx); err != nil {
		return err
	}
	var rows int
	if err = tx.QueryRowContext(ctx, `SELECT count(*) FROM conversations WHERE id=?`, o.conversation).Scan(&rows); err != nil {
		return err
	}
	if rows != 0 {
		return fmt.Errorf("conversation %q exists; fresh acquisition cannot be abandoned", o.conversation)
	}
	res, err := tx.ExecContext(ctx, `DELETE FROM conversation_ownership WHERE conversation_id=? AND owner=? AND epoch=? AND state='owned' AND handover=''`, o.conversation, o.owner, o.epoch)
	if err != nil {
		return err
	}
	if n, err := res.RowsAffected(); err != nil || n != 1 {
		if err == nil {
			err = fmt.Errorf("stale ownership epoch")
		}
		return err
	}
	if err = tx.Commit(); err != nil {
		return fmt.Errorf("abandonment commit uncertain; lock retained; inspect durable state: %w", err)
	}
	for _, f := range o.recoveryLocks {
		f.Close()
	}
	o.recoveryLocks = nil
	err = o.lock.Close()
	o.lock = nil
	return err
}

func acquireOwnershipFrom(ctx context.Context, store Store, id, host, handover, sourceHost, sourceEpoch string) (*Ownership, error) {
	return acquireOwnershipChecked(ctx, store, id, host, handover, sourceHost, sourceEpoch, false)
}

func acquireOwnershipChecked(ctx context.Context, store Store, id, host, handover, sourceHost, sourceEpoch string, fresh bool) (*Ownership, error) {
	s, err := ownershipStore(store)
	if err != nil {
		return nil, err
	}
	if id == "" || host == "" {
		return nil, fmt.Errorf("conversation and exact host instance required")
	}
	// Hash the conversation ID, never the epoch. Lock files are NEVER removed.
	f, err := openOwnershipLock(s.coexistencePath, id, true)
	if err != nil {
		return nil, err
	}
	if err := lockOwnershipFile(f); err != nil {
		f.Close()
		if ownershipLockContended(err) {
			return nil, &OwnershipConflict{Cause: fmt.Errorf("conversation %q lock contention: %w", id, err)}
		}
		return nil, err
	}
	o := &Ownership{store: s, conversation: id, owner: host, epoch: newID(), lock: f}
	success := false
	defer func() {
		if !success {
			o.Close()
		}
	}()
	tx, err := s.beginWrite(ctx, nil)
	if err != nil {
		return nil, err
	}
	defer tx.Rollback()
	if err := s.checkOwnershipContract(ctx, tx); err != nil {
		return nil, err
	}
	var state, destination, pending, owner, epoch string
	err = tx.QueryRowContext(ctx, `SELECT state,destination,handover,owner,epoch FROM conversation_ownership WHERE conversation_id=?`, id).Scan(&state, &destination, &pending, &owner, &epoch)
	if err != nil && !errors.Is(err, sql.ErrNoRows) {
		return nil, err
	}
	if fresh {
		var rows int
		if qerr := tx.QueryRowContext(ctx, `SELECT count(*) FROM conversations WHERE id=?`, id).Scan(&rows); qerr != nil {
			return nil, qerr
		}
		if err == nil || rows != 0 {
			return nil, &OwnershipConflict{Cause: fmt.Errorf("%w: %q", ErrConversationNotFresh, id)}
		}
	}
	if handover == "" {
		if err == nil && state != "released" {
			return nil, &OwnershipConflict{Cause: fmt.Errorf("conversation %q is %s; explicit matching handover or recovery required (crash recovery unsupported)", id, state)}
		}
	} else if err != nil || state != "reserved" || destination != host || pending != handover {
		return nil, fmt.Errorf("handover reservation does not match exact destination and ID; recovery unsupported")
	}
	if sourceHost != "" && (owner != sourceHost || epoch != sourceEpoch) {
		return nil, fmt.Errorf("handover reservation source does not match exact host and epoch")
	}
	_, err = tx.ExecContext(ctx, `INSERT INTO conversation_ownership(conversation_id,owner,epoch,state,destination,handover) VALUES(?,?,?,'owned',?,?) ON CONFLICT(conversation_id) DO UPDATE SET owner=excluded.owner,epoch=excluded.epoch,state='owned',destination=excluded.destination,handover=excluded.handover`, id, host, o.epoch, host, handover)
	if err != nil {
		return nil, err
	}
	if handover != "" {
		if _, err = tx.ExecContext(ctx, `INSERT INTO conversation_handovers(handover,conversation_id,destination,epoch) VALUES(?,?,?,?)`, handover, id, host, o.epoch); err != nil {
			return nil, err
		}
	}
	if err := tx.Commit(); err != nil {
		// Keep the lock on uncertain commit: caller receives the capability to close
		// explicitly, but must not admit work based on this failed acquisition.
		success = true
		return o, fmt.Errorf("ownership commit uncertain; retain lock and inspect durable state: %w", err)
	}
	success = true
	o.usable.Store(true)
	return o, nil
}

// HandoverResult returns the recorded successful claim epoch, even after later
// releases/transfers. No ownership is granted by this read-only receipt.
func HandoverResult(ctx context.Context, store Store, conversationID, destination, handoverID string) (string, error) {
	s, err := ownershipStore(store)
	if err != nil {
		return "", err
	}
	var epoch string
	err = s.db.QueryRowContext(ctx, `SELECT epoch FROM conversation_handovers WHERE handover=? AND conversation_id=? AND destination=?`, handoverID, conversationID, destination).Scan(&epoch)
	return epoch, err
}

// Release records clean relinquishment before unlocking. Errors retain the lock.
func (o *Ownership) Release(ctx context.Context) error { return o.relinquish(ctx, "released", "", "") }

// Handover durably reserves to an exact host instance and returns the unique ID.
// Success means PENDING, not transferred. Only the destination's durable claim
// completes transfer. There is deliberately no cancellation/timeout reassignment.
func (o *Ownership) Handover(ctx context.Context, destination string) (string, error) {
	if destination == "" || destination == o.owner {
		return "", fmt.Errorf("distinct exact destination instance required")
	}
	id := newID()
	err := o.ReserveHandover(ctx, destination, id)
	return id, err
}

// ReserveHandover uses an ID already accepted by the exact destination. The
// caller must establish participation before calling; this layer only persists
// the conditional reservation while retaining the source lock through commit.
func (o *Ownership) ReserveHandover(ctx context.Context, destination, id string) error {
	if destination == "" || destination == o.owner || id == "" {
		return fmt.Errorf("distinct destination and explicit handover ID required")
	}
	return o.relinquish(ctx, "reserved", destination, id)
}
func (o *Ownership) relinquish(ctx context.Context, state, destination, handover string) error {
	o.mu.Lock()
	defer o.mu.Unlock()
	if o.lock == nil {
		return fmt.Errorf("ownership capability is closed")
	}
	tx, err := o.store.beginWrite(ctx, nil)
	if err != nil {
		return err
	}
	defer tx.Rollback()
	if err = o.store.checkOwnershipContract(ctx, tx); err != nil {
		return err
	}
	if handover != "" {
		var n int
		if err := tx.QueryRowContext(ctx, `SELECT (SELECT count(*) FROM conversation_handovers WHERE handover=?) + (SELECT count(*) FROM conversation_ownership WHERE handover=?)`, handover, handover).Scan(&n); err != nil {
			return err
		}
		if n != 0 {
			return fmt.Errorf("handover ID already used")
		}
	}
	res, err := tx.ExecContext(ctx, `UPDATE conversation_ownership SET state=?,destination=?,handover=? WHERE conversation_id=? AND owner=? AND epoch=? AND state='owned'`, state, destination, handover, o.conversation, o.owner, o.epoch)
	if err != nil {
		return err
	}
	n, err := res.RowsAffected()
	if err != nil {
		return err
	}
	if n != 1 {
		return fmt.Errorf("stale ownership epoch")
	}
	if err = tx.Commit(); err != nil {
		o.usable.Store(false)
		return fmt.Errorf("relinquishment commit uncertain; lock retained; inspect durable state: %w", err)
	}
	o.usable.Store(false)
	for _, f := range o.recoveryLocks {
		f.Close()
	}
	o.recoveryLocks = nil
	err = o.lock.Close()
	o.lock = nil
	return err
}

// Close drops only the OS lock, NOT durable ownership. This models abandonment
// and deliberately blocks normal reacquisition. Prefer clean Release.
func (o *Ownership) Close() error {
	o.mu.Lock()
	defer o.mu.Unlock()
	if o.lock == nil {
		return nil
	}
	o.usable.Store(false)
	for _, f := range o.recoveryLocks {
		f.Close()
	}
	o.recoveryLocks = nil
	err := o.lock.Close()
	o.lock = nil
	return err
}

func (s *sqliteStore) checkOwnershipContract(ctx context.Context, tx *sql.Tx) error {
	d := s.coexistenceDeclaration
	var n int
	err := tx.QueryRowContext(ctx, `SELECT count(*) FROM coexistence_metadata WHERE singleton=1 AND contract=? AND schema_version=? AND (SELECT user_version FROM pragma_user_version)=?`, d.Contract, d.SchemaVersion, d.SchemaVersion).Scan(&n)
	if err != nil {
		return fmt.Errorf("coexistence contract: %w", err)
	}
	if n != 1 {
		return fmt.Errorf("coexistence contract mismatch")
	}
	return nil
}

// HandoverAlreadyClaimed is an idempotent claim receipt, NOT a capability.
// It can be returned even after the destination has subsequently released.
type HandoverAlreadyClaimed struct{ Epoch string }

func (e *HandoverAlreadyClaimed) Error() string {
	return "handover already claimed at epoch " + e.Epoch
}

// OwnershipState is read-only diagnostic state, never authority to write.
type OwnershipState struct{ Owner, Epoch, State, Destination, Handover string }

func ReadOwnership(ctx context.Context, store Store, conversationID string) (OwnershipState, error) {
	s, err := ownershipStore(store)
	if err != nil {
		return OwnershipState{}, err
	}
	var state OwnershipState
	err = s.db.QueryRowContext(ctx, `SELECT owner,epoch,state,destination,handover FROM conversation_ownership WHERE conversation_id=?`, conversationID).Scan(&state.Owner, &state.Epoch, &state.State, &state.Destination, &state.Handover)
	return state, err
}

// WithChildVisibilityOwner scopes only tab visibility mutations to an owning
// ancestor. It grants no transcript/task authority; the store rechecks the
// persisted relationship and exact ownership capability on every write.
func WithChildVisibilityOwner(ctx context.Context, ancestor string) context.Context {
	return context.WithValue(ctx, childVisibilityOwnerKey{}, ancestor)
}

type childVisibilityOwnerKey struct{}

// Caller holds the store mutex. Relationship checks cannot race store writes.
func (s *sqliteStore) childVisibilityTarget(ctx context.Context, child string) (string, error) {
	ancestor, _ := ctx.Value(childVisibilityOwnerKey{}).(string)
	if ancestor == "" {
		return child, nil
	}
	seen := map[string]bool{}
	id := child
	for id != ancestor {
		if id == "" || seen[id] {
			return "", errors.New("child visibility relationship mismatch")
		}
		seen[id] = true
		var parent, kind string
		if err := s.db.QueryRowContext(ctx, `SELECT parent_id, kind FROM conversations WHERE id = ?`, id).Scan(&parent, &kind); err != nil {
			return "", err
		}
		if kind != "subagent" {
			return "", errors.New("child visibility requires subagent descendant")
		}
		id = parent
	}
	if child == ancestor {
		return "", errors.New("child visibility requires descendant")
	}
	return ancestor, nil
}

// execVisibility is the sole installer of the transaction-scoped one-column
// exception. The owning ancestor is checked by beginOwned, not trusted metadata.
func (s *sqliteStore) execVisibilityResult(ctx context.Context, target, child, query string, args ...any) (sql.Result, StorageResult) {
	if target == child || s.coexistencePath == "" {
		return s.execTargetResult(ctx, target, query, args...)
	}
	tx, err := s.beginOwned(ctx, nil, target)
	if err != nil {
		return nil, notEntered(err)
	}
	defer tx.Rollback()
	// Repeat relationship resolution in the same write transaction.
	var n int
	err = tx.QueryRowContext(ctx, `WITH RECURSIVE ancestors(id,parent_id,kind) AS (SELECT id,parent_id,kind FROM conversations WHERE id=? UNION SELECT c.id,c.parent_id,c.kind FROM conversations c JOIN ancestors a ON c.id=a.parent_id WHERE a.kind='subagent') SELECT count(*) FROM ancestors WHERE id=?`, child, target).Scan(&n)
	if err != nil {
		return nil, notEntered(err)
	}
	if n != 1 {
		return nil, notEntered(errors.New("child visibility relationship mismatch"))
	}
	if _, err = tx.ExecContext(ctx, `INSERT INTO child_visibility VALUES (?)`, child); err != nil {
		return nil, notEntered(err)
	}
	res, err := tx.ExecContext(ctx, query, args...)
	if err != nil {
		return nil, abortMutation(ctx, tx, err)
	}
	r := commitMutation(ctx, tx, appliedRows(res))
	if r.Err != nil {
		return nil, r
	}
	return res, r
}
