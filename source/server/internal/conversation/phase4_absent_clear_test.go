package conversation

import (
	"context"
	"database/sql"
	"errors"
	"strings"
	"testing"

	"cercano/source/server/internal/chatroute"
)

func TestPhase4AbsentChatRouteClearEvidence(t *testing.T) {
	base, path, s := ownershipFixture(t)
	const id = "route"
	owner := take(t, base, s, id, "A")
	owned := WithOwnership(base, owner)
	mustCoexist(t, s.EnsureConversation(owned, id, "", ""))
	before, err := ReadOwnership(base, s, id)
	mustCoexist(t, err)

	// Same-store authority for a different target and an exact capability
	// presented to a different store both fail even when no row would match.
	other := take(t, base, s, "other", "A")
	foreign, err := OpenCoexistence(base, path, CurrentCoexistenceDeclaration())
	mustCoexist(t, err)
	defer foreign.Close()
	// Isolate the durable epoch check from the closed-capability check.
	stale := &Ownership{store: s, conversation: id, owner: owner.HostInstance(), epoch: "old-epoch"}
	stale.usable.Store(true)
	for _, tc := range []struct {
		name string
		s    *sqliteStore
		ctx  context.Context
		want string
	}{
		{"missing", s, base, "explicit ownership capability"},
		{"wrong target", s, WithOwnership(base, other), "for target"},
		{"foreign store", foreign.(*sqliteStore), owned, "foreign-store"},
		{"stale epoch", s, WithOwnership(base, stale), "stale ownership epoch"},
	} {
		t.Run(tc.name, func(t *testing.T) {
			r := tc.s.SetChatRouteResult(tc.ctx, id, nil)
			checkBoundary(t, r, OutcomeNotEntered, true)
			if !strings.Contains(r.Err.Error(), tc.want) {
				t.Fatal(r.Err)
			}
		})
	}

	checkBoundary(t, s.SetChatRouteResult(owned, id, nil), OutcomeNoOp, false)
	lost := errors.New("fixture lost absent CLEAR commit acknowledgement")
	committed := false
	ctx := context.WithValue(owned, mutationTxHooksKey{}, mutationTxHooks{commit: func(tx *sql.Tx) error {
		if err := tx.Commit(); err != nil {
			return err
		}
		committed = true
		return lost
	}})
	r := s.SetChatRouteResult(ctx, id, nil)
	var mutation *MutationError
	if !committed || r.Evidence() != OutcomeUnknown || !errors.As(r.Err, &mutation) || mutation.Err != lost {
		t.Fatalf("lost acknowledgement: committed=%v result=%+v", committed, r)
	}
	got, err := foreign.(chatroute.Store).ChatRoute(base, id)
	if err != nil || got != nil {
		t.Fatalf("expected durable absence: %v %v", got, err)
	}
	after, err := ReadOwnership(base, foreign, id)
	if err != nil || after != before {
		t.Fatalf("ownership changed: before=%+v after=%+v err=%v", before, after, err)
	}

	// A zero-row delete of an existing override is not proof of absence.
	route := chatroute.Route{Profile: "fixture", Model: "model"}
	checkBoundary(t, s.SetChatRouteResult(owned, id, &route), OutcomeCommitted, false)
	_, err = s.db.Exec(`CREATE TRIGGER ignore_fixture_route_delete BEFORE DELETE ON conversation_chat_routes BEGIN SELECT RAISE(IGNORE); END`)
	mustCoexist(t, err)
	checkBoundary(t, s.SetChatRouteResult(owned, id, nil), OutcomeUnknown, false)
	got, err = foreign.(chatroute.Store).ChatRoute(base, id)
	if err != nil || got == nil || *got != route {
		t.Fatalf("expected preserved durable override: %v %v", got, err)
	}
}
