package conversation

import (
	"context"
	"database/sql"
	"testing"
)

// filingFlag reads the connection-local filing grant row. The coexistence
// pool has exactly one connection, so conn is the one every fenced
// transaction used.
func filingFlag(t *testing.T, ctx context.Context, conn *sql.Conn) int {
	t.Helper()
	var n int
	if err := conn.QueryRowContext(ctx, `SELECT count(*) FROM temp.project_filing`).Scan(&n); err != nil {
		t.Fatalf("read filing flag: %v", err)
	}
	return n
}

// TestProjectFilingGrantEndsWithItsTransaction: the cross-chat filing grant
// lives only as long as the project change that admitted it. After a
// successful commit or a rollback it is gone from the shared connection, so a
// later write outside a project change gets ordinary per-chat authorization.
// Synthetic chats in an isolated store only.
func TestProjectFilingGrantEndsWithItsTransaction(t *testing.T) {
	isolateProjectHome(t)
	ctx, _, s := ownershipFixture(t)
	a := take(t, ctx, s, "a", "A-instance")
	b := take(t, ctx, s, "b", "A-instance")
	mustCoexist(t, s.EnsureConversation(WithOwnership(ctx, a), "a", "/synthetic", ""))
	mustCoexist(t, s.EnsureConversation(WithOwnership(ctx, b), "b", "/synthetic", ""))
	filing := WithProjectFiling(WithOwnership(ctx, a), a)

	// Successful filing: chat a's grant files chat b, then commits.
	ch, err := s.beginProjectChange(filing, 0, "b")
	mustCoexist(t, err)
	_, err = ch.Tx().ExecContext(ctx, `INSERT INTO projects(id,name) VALUES('p','P'); INSERT INTO project_memberships VALUES('b','p')`)
	mustCoexist(t, err)
	_, r := ch.commit(ctx)
	mustCoexist(t, r.Err)

	conn, err := s.db.Conn(ctx)
	mustCoexist(t, err)
	if n := filingFlag(t, ctx, conn); n != 0 {
		t.Errorf("filing grant still present after commit: %d row(s)", n)
	}
	// Ordinary authorization: outside a project change, the connection holds
	// only chat a's capability, so chat b's membership must stay fenced.
	if _, err := conn.ExecContext(ctx, `DELETE FROM project_memberships WHERE conversation_id='b'`); err == nil {
		t.Errorf("membership of chat b changed without its capability after a committed filing")
	}
	conn.Close()

	// Rolled-back filing leaves no grant either.
	ch, err = s.beginProjectChange(filing, 1, "b")
	mustCoexist(t, err)
	_, err = ch.Tx().ExecContext(ctx, `DELETE FROM project_memberships WHERE conversation_id='b'`)
	mustCoexist(t, err)
	ch.rollback(ctx, nil)

	conn, err = s.db.Conn(ctx)
	mustCoexist(t, err)
	if n := filingFlag(t, ctx, conn); n != 0 {
		t.Errorf("filing grant still present after rollback: %d row(s)", n)
	}
	if _, err := conn.ExecContext(ctx, `DELETE FROM project_memberships WHERE conversation_id='b'`); err == nil {
		t.Errorf("membership of chat b changed without its capability after a rolled-back filing")
	}
	var members int
	mustCoexist(t, conn.QueryRowContext(ctx, `SELECT count(*) FROM project_memberships WHERE conversation_id='b' AND project_id='p'`).Scan(&members))
	if members != 1 {
		t.Errorf("chat b membership = %d, want 1", members)
	}
	conn.Close() // release the single pooled connection

	// A normal fenced write by chat a still cannot touch chat b's membership.
	ch, err = s.beginProjectChange(WithOwnership(ctx, a), 1)
	mustCoexist(t, err)
	_, err = ch.Tx().ExecContext(ctx, `DELETE FROM project_memberships WHERE conversation_id='b'`)
	refused(t, err)
	ch.rollback(ctx, err)
}
