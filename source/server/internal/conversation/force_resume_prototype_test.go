//go:build unix

package conversation

import (
	"bufio"
	"context"
	"database/sql"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"reflect"
	"strings"
	"testing"
	"time"
)

const (
	forceDBName   = "force-resume-test.sqlite"
	forceThread   = "original-thread"
	forceAction   = "A dispatched external action once\n"
	forceBlocks   = `[{"type":"tool_use","id":"dispatch-1","name":"test_action","input":{}}]`
	forceBoundary = 5 * time.Second
)

func forceTestDeclaration() CoexistenceDeclaration {
	return CoexistenceDeclaration{Contract: "cercano-test-only-revocable-force-resume", SchemaVersion: 101}
}

func newForceFixture(t *testing.T, ctx context.Context) string {
	t.Helper()
	dir, err := filepath.EvalSymlinks(t.TempDir())
	mustCoexist(t, err)
	mustCoexist(t, os.Chmod(dir, 0700))
	path := filepath.Join(dir, forceDBName)
	f, err := os.OpenFile(path, os.O_CREATE|os.O_EXCL|os.O_WRONLY, 0600)
	mustCoexist(t, err)
	mustCoexist(t, f.Close())
	db, err := openCoexistenceDBWithBusyTimeout(path, "rw", 80)
	mustCoexist(t, err)
	defer db.Close()
	var mode string
	mustCoexist(t, db.QueryRowContext(ctx, "PRAGMA journal_mode=WAL").Scan(&mode))
	if mode != "wal" {
		t.Fatalf("journal mode %q, want WAL", mode)
	}
	// Fresh DDL only: include the column Append uses and the table beginOwned
	// installs triggers on. Do not call Open, PrepareCoexistence, or migrations.
	const turnDDL = "    content         TEXT NOT NULL,"
	if strings.Count(schemaSQL, turnDDL) != 1 {
		t.Fatal("fixture turn schema needs updating")
	}
	schema := strings.Replace(schemaSQL, turnDDL, turnDDL+"\n    content_json    TEXT NOT NULL DEFAULT '',", 1)
	_, err = db.ExecContext(ctx, schema+projectSchema+ownershipSchema+`
		CREATE TABLE delegated_tasks (parent_id TEXT NOT NULL);
		CREATE TABLE coexistence_metadata (
			singleton INTEGER PRIMARY KEY CHECK(singleton=1), contract TEXT NOT NULL, schema_version INTEGER NOT NULL
		);`)
	mustCoexist(t, err)
	d := forceTestDeclaration()
	_, err = db.ExecContext(ctx, `INSERT INTO coexistence_metadata VALUES(1,?,?)`, d.Contract, d.SchemaVersion)
	mustCoexist(t, err)
	_, err = db.ExecContext(ctx, fmt.Sprintf("PRAGMA user_version=%d", d.SchemaVersion))
	mustCoexist(t, err)
	_, err = OpenCoexistence(ctx, path, d)
	if err == nil || !strings.Contains(err.Error(), "unsupported coexistence declaration") {
		t.Fatalf("production opener did not refuse test declaration: %v", err)
	}
	for _, production := range []CoexistenceDeclaration{CurrentCoexistenceDeclaration(), DevelopmentCoexistenceDeclaration()} {
		if err := PreflightCoexistence(ctx, path, production); err == nil || !strings.Contains(err.Error(), "coexistence mismatch") {
			t.Fatalf("production declaration matched test fixture: %v", err)
		}
	}
	return path
}

// Use the production driver/DSN but never open an existing ownership contract:
// the bespoke adapter requires the exact test marker, including user_version.
func openForceFixture(ctx context.Context, path string) (*sqliteStore, error) {
	if filepath.Base(path) != forceDBName {
		return nil, errors.New("expected disposable Force Resume fixture")
	}
	if err := validatePrivateDirectory(filepath.Dir(path)); err != nil {
		return nil, err
	}
	db, err := openCoexistenceDBWithBusyTimeout(path, "rw", 80)
	if err != nil {
		return nil, err
	}
	d := forceTestDeclaration()
	if err := validateCoexistenceSnapshot(ctx, db, d); err != nil {
		db.Close()
		return nil, err
	}
	return &sqliteStore{db: db, coexistencePath: path, coexistenceDeclaration: d}, nil
}

// Only used after a committed test bootstrap or CAS. No stable-lock protocol
// is promised by this test contract; production admission cannot issue these.
func forceCapability(s *sqliteStore, host, epoch string) *Ownership {
	o := &Ownership{store: s, conversation: forceThread, owner: host, epoch: epoch}
	o.usable.Store(true)
	return o
}

type forceOffer struct {
	Source      OwnershipState
	Destination string
}

var (
	errForceConsent = errors.New("explicit consent required")
	errForceStale   = errors.New("stale force resume offer")
)

func takeForceOffer(ctx context.Context, s *sqliteStore, offer forceOffer, confirmed bool) (*Ownership, error) {
	if !confirmed {
		return nil, errForceConsent
	}
	old := offer.Source
	if s.coexistenceDeclaration != forceTestDeclaration() || old.State != "owned" || old.Owner == "" || old.Epoch == "" || offer.Destination == "" || offer.Destination == old.Owner {
		return nil, errors.New("requires exact owned source and distinct destination on test contract")
	}
	tx, err := s.beginWrite(ctx, nil)
	if err != nil {
		return nil, fmt.Errorf("writer admission: %w", err)
	}
	defer tx.Rollback()
	if err := s.checkOwnershipContract(ctx, tx); err != nil {
		return nil, err
	}
	epoch := newID()
	res, err := tx.ExecContext(ctx, `UPDATE conversation_ownership SET owner=?,epoch=?, destination='',handover=''
		WHERE conversation_id=? AND state='owned' AND owner=? AND epoch=? AND destination=? AND handover=?`,
		offer.Destination, epoch, forceThread, old.Owner, old.Epoch, old.Destination, old.Handover)
	if err != nil {
		return nil, err
	}
	n, err := res.RowsAffected()
	if err != nil {
		return nil, err
	}
	if n != 1 {
		return nil, errForceStale
	}
	if err := tx.Commit(); err != nil {
		return nil, fmt.Errorf("cutover commit uncertain: %w", err)
	}
	return forceCapability(s, offer.Destination, epoch), nil
}

func forceBootA(t *testing.T, ctx context.Context, s *sqliteStore) *Ownership {
	t.Helper()
	tx, err := s.beginWrite(ctx, nil)
	mustCoexist(t, err)
	defer tx.Rollback()
	mustCoexist(t, s.checkOwnershipContract(ctx, tx))
	epoch := newID()
	_, err = tx.ExecContext(ctx, `INSERT INTO conversation_ownership(conversation_id,owner,epoch,state) VALUES(?,?,?,'owned')`, forceThread, "A", epoch)
	mustCoexist(t, err)
	mustCoexist(t, tx.Commit())
	o := forceCapability(s, "A", epoch)
	owned := WithOwnership(ctx, o)
	mustCoexist(t, s.EnsureConversation(owned, forceThread, "", ""))
	mustCoexist(t, s.Append(owned, forceTurn("a-dispatch")))
	// One actual out-of-database effect, with no deduplication hiding a replay.
	f, err := os.OpenFile(forceSentinel(s), os.O_CREATE|os.O_APPEND|os.O_WRONLY, 0600)
	mustCoexist(t, err)
	_, err = io.WriteString(f, forceAction)
	closeErr := f.Close()
	mustCoexist(t, err)
	mustCoexist(t, closeErr)
	return o
}

func forceSentinel(s *sqliteStore) string { return s.coexistencePath + ".action" }

func forceTurn(id string) Turn {
	t := Turn{ID: id, ConversationID: forceThread, Role: "assistant"}
	switch id {
	case "a-dispatch":
		t.Content, t.BlocksJSON, t.CreatedAt = "Dispatch external action", forceBlocks, time.Unix(10, 0).UTC()
	case "b-resumed":
		t.Role, t.Content, t.CreatedAt = "user", "Continue on B", time.Unix(20, 0).UTC()
	case "a-late":
		t.Content, t.CreatedAt = "Late result from old A", time.Unix(30, 0).UTC()
	}
	return t
}

type forceRequest struct {
	Op        string
	Offer     forceOffer
	Confirmed bool
}

type forceReply struct {
	Status string
	Epoch  string
	State  OwnershipState
}

// Launched only by the harness. Commands are barriers: A does not release its
// capability while paused; only an explicit wake asks it to perform the late write.
func TestForceResumePrototypeProcess(t *testing.T) {
	role := os.Getenv("CERCANO_FORCE_TEST_ROLE")
	if role == "" {
		t.Skip("subprocess entry point")
	}
	if role != "A" && role != "A-held" && role != "B" {
		t.Fatalf("unknown host role %q", role)
	}
	ctx, cancel := context.WithTimeout(context.Background(), 25*time.Second)
	defer cancel()
	s, err := openForceFixture(ctx, os.Getenv("CERCANO_FORCE_TEST_DB"))
	mustCoexist(t, err)
	defer s.Close()
	var o *Ownership
	var held *sql.Tx
	dec, enc := json.NewDecoder(os.Stdin), json.NewEncoder(os.Stdout)
	ready := forceReply{Status: "ready"}
	if role != "B" {
		o = forceBootA(t, ctx, s)
		ready.Epoch = o.Epoch()
		if role == "A-held" {
			held, err = s.beginOwned(WithOwnership(ctx, o), nil, forceThread)
			mustCoexist(t, err)
			defer held.Rollback()
			_, err = held.ExecContext(ctx, `UPDATE conversations SET title='A pre-cutover writer' WHERE id=?`, forceThread)
			mustCoexist(t, err)
		}
	}
	mustCoexist(t, enc.Encode(ready))
	for {
		var req forceRequest
		if err := dec.Decode(&req); err == io.EOF {
			return
		} else {
			mustCoexist(t, err)
		}
		reply := forceReply{Status: "ok"}
		switch req.Op {
		case "release-writer":
			if held == nil {
				t.Fatal("no held writer")
			}
			mustCoexist(t, held.Commit())
			held = nil
		case "wake":
			if role == "B" || held != nil || !o.usable.Load() {
				t.Fatal("expected A's original locally usable capability and no held writer")
			}
			err := s.Append(WithOwnership(ctx, o), forceTurn("a-late"))
			if err == nil || !strings.Contains(err.Error(), "stale ownership epoch") {
				t.Fatalf("late append not rejected by epoch fence: %v", err)
			}
			reply = forceReply{Status: "fenced", Epoch: o.Epoch()}
		case "observe":
			reply.State, err = ReadOwnership(ctx, s, forceThread)
			mustCoexist(t, err)
		case "takeover":
			if role != "B" || req.Offer.Destination != "B" || o != nil {
				t.Fatal("takeover requires unowned B and a B offer")
			}
			o, err = takeForceOffer(ctx, s, req.Offer, req.Confirmed)
			if err == nil {
				reply.Epoch = o.Epoch()
				break
			}
			if o != nil {
				t.Fatal("failed takeover returned authority")
			}
			var code interface{ Code() int }
			switch {
			case errors.Is(err, errForceConsent):
				reply.Status = "no-consent"
			case errors.Is(err, errForceStale):
				reply.Status = "stale"
			case errors.As(err, &code) && code.Code()&0xff == 5 && strings.HasPrefix(err.Error(), "writer admission:"):
				reply.Status = "writer-busy"
			default:
				t.Fatal(err)
			}
		case "append":
			if role != "B" || o == nil {
				t.Fatal("no committed B capability")
			}
			history, err := s.GetTurns(ctx, forceThread)
			mustCoexist(t, err)
			checkForceTurns(t, history, "a-dispatch")
			// Resume only the explicit new input, never the stored tool intent.
			mustCoexist(t, s.Append(WithOwnership(ctx, o), forceTurn("b-resumed")))
		default:
			t.Fatalf("unknown host command %q", req.Op)
		}
		mustCoexist(t, enc.Encode(reply))
	}
}

// Explicit OS pipes let the harness bound reads/writes without scanner or Wait
// goroutines. Closing stdin requests exit; CommandContext kills a stuck child,
// and cleanup always reaps it before the disposable directory is removed.
type forceHost struct {
	role string
	in   *os.File
	out  *os.File
	read *bufio.Reader
}

func startForceHost(t *testing.T, testCtx context.Context, path, role string) *forceHost {
	t.Helper()
	inRead, inWrite, err := os.Pipe()
	mustCoexist(t, err)
	defer inRead.Close()
	t.Cleanup(func() { inWrite.Close() })
	outRead, outWrite, err := os.Pipe()
	mustCoexist(t, err)
	defer outWrite.Close()
	t.Cleanup(func() { outRead.Close() })
	ctx, cancel := context.WithCancel(testCtx)
	cmd := exec.CommandContext(ctx, os.Args[0], "-test.run=^TestForceResumePrototypeProcess$")
	cmd.Env = append(os.Environ(), "CERCANO_FORCE_TEST_ROLE="+role, "CERCANO_FORCE_TEST_DB="+path)
	cmd.Stdin, cmd.Stdout, cmd.Stderr = inRead, outWrite, os.Stderr
	if err := cmd.Start(); err != nil {
		cancel()
		t.Fatal(err)
	}
	t.Cleanup(func() {
		defer cancel()
		inWrite.Close()
		if t.Failed() {
			cancel()
		}
		// Reap even on failure, with a short kill deadline on normal shutdown.
		timer := time.AfterFunc(forceBoundary, cancel)
		defer timer.Stop()
		if err := cmd.Wait(); err != nil && !t.Failed() {
			t.Errorf("reaping %s (pid %d): %v", role, cmd.Process.Pid, err)
		}
	})
	t.Logf("started %s pid=%d", role, cmd.Process.Pid)
	return &forceHost{role: role, in: inWrite, out: outRead, read: bufio.NewReader(outRead)}
}

func (h *forceHost) recv(t *testing.T, deadline time.Time) forceReply {
	t.Helper()
	mustCoexist(t, h.out.SetReadDeadline(deadline))
	line, err := h.read.ReadBytes('\n')
	if err != nil {
		t.Fatalf("%s barrier: %v, partial reply %q", h.role, err, line)
	}
	var reply forceReply
	if err := json.Unmarshal(line, &reply); err != nil {
		t.Fatalf("%s reply %q: %v", h.role, line, err)
	}
	return reply
}

func (h *forceHost) call(t *testing.T, req forceRequest, bound time.Duration) forceReply {
	t.Helper()
	deadline := time.Now().Add(bound)
	mustCoexist(t, h.in.SetWriteDeadline(deadline))
	mustCoexist(t, json.NewEncoder(h.in).Encode(req))
	return h.recv(t, deadline)
}

func checkForceTurns(t *testing.T, turns []Turn, ids ...string) {
	t.Helper()
	if len(turns) != len(ids) {
		t.Fatalf("history: got %+v, want turn IDs %v", turns, ids)
	}
	for i, id := range ids {
		want := forceTurn(id)
		got := turns[i]
		if got.ConversationID != want.ConversationID || got.ID != want.ID || got.Content != want.Content || got.Role != want.Role || got.BlocksJSON != want.BlocksJSON || !got.CreatedAt.Equal(want.CreatedAt) {
			t.Fatalf("turn %d: got %+v, want %+v", i, got, want)
		}
	}
}

func TestForceResumePrototype(t *testing.T) {
	for _, role := range []string{"A", "A-held"} {
		t.Run(role, func(t *testing.T) {
			ctx, cancel := context.WithTimeout(context.Background(), 25*time.Second)
			t.Cleanup(cancel)
			path := newForceFixture(t, ctx)
			observer, err := openForceFixture(ctx, path)
			mustCoexist(t, err)
			t.Cleanup(func() { observer.Close() })
			a := startForceHost(t, ctx, path, role)
			readyA := a.recv(t, time.Now().Add(forceBoundary))
			if readyA.Status != "ready" || readyA.Epoch == "" {
				t.Fatalf("A readiness: %+v", readyA)
			}
			b := startForceHost(t, ctx, path, "B")
			if got := b.recv(t, time.Now().Add(forceBoundary)); got.Status != "ready" {
				t.Fatalf("B readiness: %+v", got)
			}
			// B observes the offer while A is alive but parked at the wake barrier.
			// The bounded silence probe is test IPC, not production RPC admission.
			mustCoexist(t, a.out.SetReadDeadline(time.Now().Add(40*time.Millisecond)))
			if line, err := a.read.ReadBytes('\n'); len(line) != 0 || !errors.Is(err, os.ErrDeadlineExceeded) {
				t.Fatalf("parked A should be silent, got %q: %v", line, err)
			}
			old := OwnershipState{Owner: "A", Epoch: readyA.Epoch, State: "owned"}
			if got := b.call(t, forceRequest{Op: "observe"}, forceBoundary); got.State != old {
				t.Fatalf("B observation: %+v, want %+v", got, old)
			}
			check := func(want OwnershipState, title string, ids ...string) []Turn {
				t.Helper()
				got, err := ReadOwnership(ctx, observer, forceThread)
				mustCoexist(t, err)
				if got != want {
					t.Fatalf("durable ownership: got %+v, want %+v", got, want)
				}
				var gotTitle string
				mustCoexist(t, observer.db.QueryRowContext(ctx, `SELECT title FROM conversations WHERE id=?`, forceThread).Scan(&gotTitle))
				if gotTitle != title {
					t.Fatalf("title %q, want %q", gotTitle, title)
				}
				history, err := observer.GetTurns(ctx, forceThread)
				mustCoexist(t, err)
				checkForceTurns(t, history, ids...)
				effect, err := os.ReadFile(forceSentinel(observer))
				mustCoexist(t, err)
				if string(effect) != forceAction {
					t.Fatalf("external effect repeated or changed: %q", effect)
				}
				return history
			}
			check(old, "", "a-dispatch")
			offerB := forceOffer{Source: old, Destination: "B"}
			// A second destination's delayed offer uses the same observed epoch;
			// the coordinator submits it on its independent SQLite connection.
			offerC := forceOffer{Source: old, Destination: "C"}
			tryB := func(offer forceOffer, consent bool, want string, bound time.Duration) string {
				t.Helper()
				got := b.call(t, forceRequest{Op: "takeover", Offer: offer, Confirmed: consent}, bound)
				if got.Status != want || (got.Epoch != "") != (want == "ok") {
					t.Fatalf("takeover reply: %+v, want %q (epoch only on success)", got, want)
				}
				return got.Epoch
			}
			tryB(offerB, false, "no-consent", forceBoundary)
			check(old, "", "a-dispatch")
			title := ""
			if role == "A-held" {
				start := time.Now()
				tryB(offerB, true, "writer-busy", 2*time.Second)
				t.Logf("confirmed takeover refused at writer admission in %v", time.Since(start))
				check(old, "", "a-dispatch")
				if got := a.call(t, forceRequest{Op: "release-writer"}, forceBoundary); got.Status != "ok" {
					t.Fatalf("writer release: %+v", got)
				}
				title = "A pre-cutover writer"
				check(old, title, "a-dispatch")
			}
			if role == "A" {
				for _, wrong := range []OwnershipState{
					{Owner: "other", Epoch: old.Epoch, State: "owned"},
					{Owner: old.Owner, Epoch: "other-epoch", State: "owned"},
				} {
					tryB(forceOffer{Source: wrong, Destination: "B"}, true, "stale", forceBoundary)
					check(old, title, "a-dispatch")
				}
			}
			epoch := tryB(offerB, true, "ok", forceBoundary)
			if epoch == old.Epoch {
				t.Fatal("takeover reused revoked epoch")
			}
			current := OwnershipState{Owner: "B", Epoch: epoch, State: "owned"}
			check(current, title, "a-dispatch")
			if got := b.call(t, forceRequest{Op: "append"}, forceBoundary); got.Status != "ok" {
				t.Fatalf("same-thread append: %+v", got)
			}
			if title == "" {
				title = "Continue on B" // production Append derives the first user title
			}
			before := check(current, title, "a-dispatch", "b-resumed")
			if cap, err := takeForceOffer(ctx, observer, offerC, true); cap != nil || !errors.Is(err, errForceStale) {
				t.Fatalf("competing old offer: capability=%v err=%v", cap != nil, err)
			}
			if got := a.call(t, forceRequest{Op: "wake"}, forceBoundary); got.Status != "fenced" || got.Epoch != old.Epoch {
				t.Fatalf("late write: %+v", got)
			}
			after := check(current, title, "a-dispatch", "b-resumed")
			if !reflect.DeepEqual(before, after) {
				t.Fatalf("late writer changed history: before=%+v after=%+v", before, after)
			}
		})
	}
}
