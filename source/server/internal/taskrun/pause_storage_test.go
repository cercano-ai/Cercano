package taskrun

import (
	"context"
	"database/sql"
	"encoding/json"
	"errors"
	"fmt"
	"path/filepath"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"cercano/source/server/internal/broker"
	"cercano/source/server/internal/conversation"
	"cercano/source/server/internal/dispatch"
)

// Reply gate wraps real SQLite writes. A trigger forces rollback; reply faults
// are injected only after SQLite acknowledges the conditional update.
type budgetProbeBase interface {
	conversation.TaskStore
	conversation.SafePauseStore
	taskStorageResults
	taskStartResults
	pauseResults
	claimResults
}
type budgetProbe struct {
	budgetProbeBase
	op       string
	after    func(bool, conversation.StorageResult) (bool, conversation.StorageResult)
	finishes *atomic.Int32
}

func (b budgetProbe) FinishTaskResult(ctx context.Context, t conversation.TaskRecord) (conversation.TaskFinishOutcome, conversation.StorageResult) {
	b.finishes.Add(1)
	return b.budgetProbeBase.FinishTaskResult(ctx, t)
}

func (b budgetProbe) CommitSafePauseResult(ctx context.Context, p, id string, old, next, partial json.RawMessage) (bool, conversation.StorageResult) {
	ok, r := b.budgetProbeBase.CommitSafePauseResult(ctx, p, id, old, next, partial)
	if b.op == "pause" {
		return b.after(ok, r)
	}
	return ok, r
}
func (b budgetProbe) ClaimSafePauseResult(ctx context.Context, p, id string, old, next json.RawMessage) (bool, conversation.StorageResult) {
	ok, r := b.budgetProbeBase.ClaimSafePauseResult(ctx, p, id, old, next)
	if b.op != "pause" {
		return b.after(ok, r)
	}
	return ok, r
}
func TestScopedBudgetStorage(t *testing.T) {
	for _, op := range []string{"pause", "approve", "decline"} {
		for _, mode := range []string{"normal", "rollback", "lost", "lost-fenced", "committed-error", "committed-error-fenced", "panic"} {
			t.Run(op+"/"+mode, func(t *testing.T) {
				fenced := strings.HasSuffix(mode, "-fenced")
				mode := strings.TrimSuffix(mode, "-fenced")
				committedError := mode == "committed-error"
				unknown := mode == "lost" || mode == "panic"
				blocked := unknown || committedError
				ctx, cancel := context.WithTimeout(t.Context(), 5*time.Second)
				defer cancel()
				ck := func(err error) {
					t.Helper()
					if err != nil {
						t.Fatal(err)
					}
				}
				path := filepath.Join(t.TempDir(), "probe.db")
				ck(conversation.PrepareCoexistence(ctx, path))
				store, err := conversation.OpenCoexistence(ctx, path, conversation.CurrentCoexistenceDeclaration())
				ck(err)
				defer store.Close()
				owner, err := conversation.AcquireOwnership(ctx, store, "parent", "old")
				ck(err)
				defer owner.Close()
				foreign, err := conversation.AcquireOwnership(ctx, store, "foreign", "old")
				ck(err)
				defer foreign.Close()
				ck(store.EnsureConversation(conversation.WithOwnership(ctx, owner), "parent", "", ""))
				ck(store.EnsureConversation(conversation.WithOwnership(ctx, foreign), "foreign", "", ""))
				a := broker.NewAdmission("old")
				ident := broker.Owner{Conversation: "parent", Host: "old", Epoch: owner.Epoch()}
				ck(a.RegisterOwner(ident))
				ck(a.RegisterOwner(broker.Owner{Conversation: "foreign", Host: "old", Epoch: foreign.Epoch()}))
				db, err := sql.Open("sqlite", path)
				ck(err)
				defer db.Close()
				if mode == "rollback" {
					target := "safe_paused"
					if op != "pause" {
						target = "running"
					}
					_, err = db.ExecContext(ctx, fmt.Sprintf(`CREATE TRIGGER probe_fail BEFORE UPDATE OF pause_json ON delegated_tasks WHEN NEW.status='%s' BEGIN SELECT RAISE(FAIL,'probe force rollback'); END`, target))
					ck(err)
				}
				fault := errors.New("probe ordinary reply error")
				seen := make(chan conversation.MutationEvidence, 1)
				gate := make(chan struct{})
				defer func() {
					select {
					case <-gate:
					default:
						close(gate)
					}
				}()
				parked := make(chan string, 1)
				pauseReply := make(chan error, 1)
				pausePanic := make(chan any, 1)
				var entries, resumes, completions atomic.Int32
				var calls, finishes atomic.Int32
				probe := budgetProbe{store.(budgetProbeBase), op, func(ok bool, r conversation.StorageResult) (bool, conversation.StorageResult) {
					if calls.Add(1) > 1 {
						return ok, r
					}
					if mode == "lost" && ok && r.Evidence() == conversation.OutcomeCommitted && r.Err == nil {
						ok = false
						r = conversation.NewStorageResult(conversation.OutcomeUnknown, fault)
					}
					if committedError && ok && r.Evidence() == conversation.OutcomeCommitted && r.Err == nil {
						r = conversation.NewStorageResult(conversation.OutcomeCommitted, fault)
					}
					if committedError && (!ok || r.Err != fault || r.Evidence() != conversation.OutcomeCommitted) {
						panic("expected applied=true, committed evidence and original error")
					}
					seen <- r.Evidence()
					<-gate
					if mode == "panic" {
						panic(fault)
					}
					return ok, r
				}, &finishes}
				m, err := NewPreparedOwnedCompletion(probe, func(child context.Context, spec dispatch.Spec) (dispatch.Result, error) {
					entries.Add(1)
					defer func() {
						if p := recover(); p != nil {
							pausePanic <- p
							panic(p)
						}
					}()
					partial := dispatch.Result{Text: "partial fixture"}
					c, err := spec.BudgetPause(child, dispatch.BudgetPause{Checkpoint: []byte("fixture only"), Iterations: 1, OriginalIterations: 1, Partial: partial})
					pauseReply <- err
					if err == nil && c.Iterations > 1 {
						resumes.Add(1)
						return dispatch.Result{Text: "continued fixture"}, nil
					}
					return partial, err
				}, func(context.Context, broker.Owner, string) error { completions.Add(1); return nil }, a, func(_ context.Context, p string) (*conversation.Ownership, error) {
					if p == "parent" {
						return owner, nil
					}
					if p == "foreign" {
						return foreign, nil
					}
					return nil, errors.New("not owned")
				})
				ck(err)
				defer func() { _ = m.Close(ctx) }()
				ck(m.EnableBudgetExtensions(func(context.Context, string) bool { return true }))
				ck(m.SetBudgetLifetimeMultiplier(3))
				m.budgetNotify = func(_ context.Context, o broker.Owner, p string) error { parked <- p; return nil }
				task, err := m.Launch(ctx, dispatch.Spec{ConversationID: "parent", Task: "fixture"})
				ck(err)
				read := func() (string, string, SafePause) {
					t.Helper()
					var status, result, raw string
					ck(db.QueryRowContext(ctx, `SELECT status,result_json,pause_json FROM delegated_tasks WHERE id=?`, task.ID).Scan(&status, &result, &raw))
					var p SafePause
					if raw != "" {
						p, err = DecodeSafePause([]byte(raw))
						ck(err)
					}
					return status, result, p
				}
				snap := func(label string) broker.AdmissionSnapshot {
					v := a.Snapshot(ident)
					for _, tk := range v.Tickets {
						if tk.OriginalOwner != ident {
							t.Fatal("wrong owner")
						}
						t.Logf("%s ticket=%v->%v task-attributed=%t unresolved=%t unknown=%d required=%d handoffs=%d failedJoins=%d", label, tk.InitialKind, tk.CurrentKind, tk.OperationID == task.ID, tk.Unresolved, tk.Scope.UnknownWrites, tk.Scope.RequiredWritesPending, tk.Scope.PendingHandoffs, tk.Scope.JoinFailures)
					}
					t.Logf("%s tickets=%d unresolved=%d", label, len(v.Tickets), v.UnresolvedWork)
					return v
				}
				readLog := func(label, want string) SafePause {
					st, result, p := read()
					t.Logf("%s row=%s pending=%t decision=%s nonce=%t partial=%t", label, st, p.Ledger.Pending != nil, p.Ledger.Terminal, p.Owner != "", strings.Contains(result, "partial fixture"))
					if st != want {
						t.Fatalf("state %s want %s", st, want)
					}
					return p
				}
				evidence := func() {
					select {
					case ev := <-seen:
						want := conversation.OutcomeCommitted
						if mode == "lost" {
							want = conversation.OutcomeUnknown
						}
						if mode == "rollback" {
							want = conversation.OutcomeRolledBack
						}
						if ev != want {
							t.Fatal(ev, want)
						}
						t.Logf("SQLite boundary evidence=%v", ev)
					case <-ctx.Done():
						t.Fatal(ctx.Err())
					}
				}
				waitParked := func() {
					select {
					case <-parked:
					case <-ctx.Done():
						t.Fatal(ctx.Err())
					}
				}
				expectBusy := func() {
					_, e := a.CloseOwner(ident, nil)
					if !errors.Is(e, broker.ErrAdmissionBusy) {
						t.Fatalf("owner close: %v", e)
					}
					t.Log("ordinary close busy")
				}
				var ticketID string
				checkFlight := func(v broker.AdmissionSnapshot) {
					t.Helper()
					for _, tk := range v.Tickets {
						if (op == "pause") == (tk.CurrentKind == broker.TaskExecutionWork) {
							if tk.Scope.UnreportedWrites != 1 || tk.OperationID != task.ID {
								t.Fatalf("unregistered boundary: %+v", tk)
							}
							wantHandoffs := 1
							if op == "pause" {
								wantHandoffs++ // execution also reserved terminal completion
							}
							if tk.Scope.PendingHandoffs != wantHandoffs || tk.Scope.JoinFailures != 0 {
								t.Fatalf("handoff not reserved before storage reply: %+v", tk)
							}
							ticketID = tk.ID
						}
					}
					if ticketID == "" {
						t.Fatal("missing boundary ticket")
					}
				}
				observed := make(chan error, 1)
				var observations atomic.Int32
				observe := func() {
					a.SetDiagnosticObserver(func(event broker.DiagnosticEvent) {
						if event.Transition != "scope_persistence_unresolved" || observations.Add(1) != 1 {
							return
						}
						observed <- func() error {
							// The gate keeps the producer in storage until setup is done.
							// Avoid ever deadlocking a goroutine on the pre-fix code.
							if !m.mu.TryLock() {
								return errors.New("diagnostic observer ran while Manager.mu was held")
							}
							m.mu.Unlock()
							if m.PendingBudgetReviews("parent") {
								return errors.New("reentrant observer saw an offerable budget review")
							}
							if _, err := m.Wait(ctx, "parent", task.ID); !errors.Is(err, errBudgetUncertain) {
								return fmt.Errorf("reentrant Wait did not see the fence: %v", err)
							}
							if event.Ticket == nil || event.Ticket.ID != ticketID || event.Ticket.Scope.UnknownWrites != 1 {
								return fmt.Errorf("observer received wrong ticket: %+v", event.Ticket)
							}
							for _, tk := range a.Snapshot(ident).Tickets {
								if tk.ID == ticketID && tk.Unresolved && tk.Scope.UnknownWrites == 1 && tk.Scope.UnreportedWrites == 0 {
									return nil
								}
							}
							return errors.New("observer did not see recorded uncertainty on the original ticket")
						}()
					})
				}
				checkObserver := func() {
					t.Helper()
					select {
					case err := <-observed:
						ck(err)
					default:
						t.Fatal("uncertainty observer did not run before return or unwind")
					}
				}
				fence := func() {
					observe()
					if fenced {
						_, err := a.ForceCloseOwner(ident)
						ck(err)
					}
				}
				reviewer, _ := m.BindBudgetReviewer("parent")
				outsider, _ := m.BindBudgetReviewer("foreign")
				if op == "pause" {
					evidence()
					v := snap("in-flight")
					checkFlight(v)
					if len(v.Tickets) != 1 {
						t.Fatal("want task ticket")
					}
					expectBusy()
					if mode == "rollback" {
						readLog("before reply", "running")
					} else {
						readLog("before reply", "safe_paused")
					}
					fence()
					close(gate)
					if mode == "normal" {
						waitParked()
						expectBusy()
					} else if mode == "panic" {
						select {
						case p := <-pausePanic:
							if p != fault {
								t.Fatalf("pause did not propagate original panic: %v", p)
							}
						case <-ctx.Done():
							t.Fatal(ctx.Err())
						}
					} else {
						select {
						case e := <-pauseReply:
							if e == nil || ((mode == "lost" || committedError) && e != fault) {
								t.Fatal(e)
							}
							t.Logf("pause returned: %v", e)
						case <-ctx.Done():
							t.Fatal(ctx.Err())
						}
					}
					if unknown {
						checkObserver()
					}
				} else {
					waitParked()
					p := readLog("before claim", "safe_paused")
					req := p.Ledger.Pending.ID
					if err := outsider.Decide(ctx, task.ID, req, true); err == nil || !strings.Contains(err.Error(), "immediate parent") {
						t.Fatal("foreign approval", err)
					}
					readLog("after foreign denial", "safe_paused")
					approved := op == "approve"
					type decisionReply struct {
						err      error
						panicked any
					}
					reply := make(chan decisionReply, 1)
					go func() {
						defer func() {
							if p := recover(); p != nil {
								reply <- decisionReply{panicked: p}
							}
						}()
						reply <- decisionReply{err: reviewer.Decide(ctx, task.ID, req, approved)}
					}()
					evidence()
					v := snap("in-flight")
					checkFlight(v)
					if len(v.Tickets) != 2 || v.Work[broker.PersistenceWork] != 1 {
						t.Fatal("want review persistence plus task ticket")
					}
					expectBusy()
					if mode == "rollback" {
						readLog("before reply", "safe_paused")
					} else {
						p = readLog("before reply", "running")
						if p.Ledger.Pending != nil || (p.Owner != "") != approved || (p.Ledger.Terminal == "declined") == approved {
							t.Fatalf("bad durable decision %+v", p.Ledger)
						}
					}
					fence()
					close(gate)
					select {
					case r := <-reply:
						if mode == "panic" {
							if r.panicked != fault || r.err != nil {
								t.Fatalf("review did not propagate original panic: %+v", r)
							}
						} else if r.panicked != nil || (r.err == nil) != (mode == "normal") || (blocked && r.err != fault) {
							t.Fatalf("unexpected review reply: %+v", r)
						}
						t.Logf("review error=%v panic=%v", r.err, r.panicked)
					case <-ctx.Done():
						t.Fatal(ctx.Err())
					}
					if unknown {
						checkObserver()
					}
					if blocked {
						select {
						case e := <-pauseReply:
							t.Fatalf("blocked decision signaled executor: %v", e)
						default:
							t.Log("executor handoff unfulfilled")
						}
						if _, err := m.Wait(ctx, "parent", task.ID); !errors.Is(err, errBudgetUncertain) {
							t.Fatal("ambiguous Wait", err)
						}
						if !fenced {
							if _, err := m.Stop(ctx, "parent", task.ID); !errors.Is(err, errBudgetUncertain) {
								t.Fatal("ambiguous Stop", err)
							}
						}
						v := snap("after blocked reply")
						if len(v.Tickets) != 2 || v.Work[broker.TaskExecutionWork] != 1 || v.Work[broker.PersistenceWork] != 1 {
							t.Fatal("unexpected retained review accounting")
						}
						if m.PendingBudgetReviews("parent") {
							t.Fatal("blocked request still offered")
						}
						if tool, _ := reviewer.ClaimBudgetReview(); tool != nil {
							t.Fatal("blocked request still claimable")
						}
						if !fenced {
							expectBusy()
						}
						for _, another := range []bool{approved, !approved} {
							if e := reviewer.Decide(ctx, task.ID, req, another); !(errors.Is(e, errBudgetUncertain) || fenced && errors.Is(e, broker.ErrAdmissionClosed)) {
								t.Fatalf("retry %t: %v", another, e)
							}
						}
						if _, raw, ok, e := ClaimBudgetPause(conversation.WithOwnership(ctx, owner), store.(conversation.SafePauseStore), "parent", task.ID, req); ok || len(raw) != 0 || !errors.Is(e, sql.ErrNoRows) {
							t.Fatal("duplicate returned checkpoint", ok, e)
						}
					} else {
						if mode == "rollback" {
							v := snap("after rollback reply")
							if len(v.Tickets) != 1 || v.UnresolvedWork != 0 {
								t.Fatal("unexpected retained review accounting")
							}
							select {
							case <-pauseReply:
								t.Fatal("rollback woke executor")
							default:
							}
							_, err := db.ExecContext(ctx, `DROP TRIGGER probe_fail`)
							ck(err)
							ck(reviewer.Decide(ctx, task.ID, req, approved))
						}
						select {
						case e := <-pauseReply:
							if (e == nil) != approved {
								t.Fatal(e)
							}
						case <-ctx.Done():
							t.Fatal(ctx.Err())
						}
						if e := reviewer.Decide(ctx, task.ID, req, approved); e == nil {
							t.Fatal("duplicate accepted")
						}
						_, err = m.Wait(ctx, "parent", task.ID)
						ck(err)
					}
				}
				if op == "pause" && mode == "rollback" {
					_, err = m.Wait(ctx, "parent", task.ID)
					ck(err)
				}
				ck(m.Close(ctx))
				var wantObservations int32
				if unknown {
					wantObservations = 1
				}
				if n := observations.Load(); n != wantObservations {
					t.Fatalf("uncertainty observer called %d times, want %d", n, wantObservations)
				}
				v := snap("after manager close")
				want := "safe_paused"
				if op == "pause" && mode == "rollback" {
					want = "failed"
				}
				if op != "pause" {
					want = "failed"
					if op == "approve" {
						want = "completed"
					}
					if blocked {
						want = "running"
					}
				}
				after := readLog("after manager close", want)
				if blocked {
					if op == "pause" && mode == "panic" && len(pauseReply) != 0 {
						t.Fatal("pause returned instead of unwinding")
					}
					if finishes.Load() != 0 {
						t.Fatal("attempted terminal write after blocked budget transition")
					}
					_, partial, _ := read()
					if !strings.Contains(partial, "partial fixture") || (after.Ledger.Pending != nil) != (op == "pause") || (after.Owner != "") != (op == "approve") || (after.Ledger.Terminal == "declined") != (op == "decline") {
						t.Fatalf("ambiguous transition changed after close: %+v", after.Ledger)
					}
				}
				if len(parked) != 0 {
					t.Fatal("unexpected budget notification")
				}
				n := int32(0)
				if op == "approve" && !blocked {
					n = 1
				}
				if entries.Load() != 1 || resumes.Load() != n {
					t.Fatalf("entries=%d resumes=%d", entries.Load(), resumes.Load())
				}
				t.Logf("entries=%d resumes=%d completion callbacks=%d manager unresolved terminal=%d", entries.Load(), resumes.Load(), completions.Load(), len(m.UnresolvedTerminalOutcomes("parent")))
				wantCallbacks := int32(1)
				if blocked || op == "pause" && mode == "normal" {
					wantCallbacks = 0
				}
				if completions.Load() != wantCallbacks {
					t.Fatalf("callbacks %d want %d", completions.Load(), wantCallbacks)
				}
				if committedError {
					if !fenced {
						expectBusy()
					}
					if calls.Load() != 1 || len(v.Tickets) != 1 || v.Tickets[0].ID != ticketID || v.UnresolvedWork != 0 ||
						v.Tickets[0].Scope != (broker.ScopeDiagnostic{Sealed: true, OutstandingJoins: 1, PendingHandoffs: 1, JoinFailures: 1}) {
						t.Fatalf("expected only the failed handoff on the original boundary ticket: %+v", v)
					}
					return
				}
				if unknown {
					if calls.Load() != 1 || len(v.Tickets) != 1 || v.Tickets[0].ID != ticketID || v.UnresolvedWork != 1 || v.Tickets[0].Scope != (broker.ScopeDiagnostic{Sealed: true, UnknownWrites: 1}) {
						t.Fatalf("expected original boundary ticket: %+v", v)
					}
					if !fenced {
						expectBusy()
					}
					if other, e := conversation.AcquireOwnership(ctx, store, "parent", "next"); e == nil {
						other.Close()
						t.Fatal("successor acquired blocked owner")
					}
					return
				}
				if len(v.Tickets) != 0 || v.UnresolvedWork != 0 {
					t.Fatal("unexpected blocker")
				}
				c, err := a.CloseOwner(ident, nil)
				ck(err)
				ht, err := a.AdmitHostWork(broker.PersistenceWork)
				ck(err)
				ck(owner.Release(ctx))
				ck(c.Relinquished())
				ck(ht.Complete())
				reopened, err := conversation.OpenCoexistence(ctx, path, conversation.CurrentCoexistenceDeclaration())
				ck(err)
				defer reopened.Close()
				next, err := conversation.AcquireOwnership(ctx, reopened, "parent", "next")
				ck(err)
				defer next.Close()
				if next.Epoch() == ident.Epoch {
					t.Fatal("same epoch")
				}
				r, err := reopened.(conversation.TaskStore).GetTask(ctx, "parent", task.ID)
				ck(err)
				if r.Status != want {
					t.Fatal(r.Status, want)
				}
				t.Logf("released; successor acquired new epoch and read %s", r.Status)
			})
		}
	}
}
