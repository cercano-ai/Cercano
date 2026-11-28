package taskrun

import (
	"encoding/json"
	"errors"
	"math"
	"reflect"
	"strings"
	"testing"
)

func testLedger(t *testing.T) BudgetLedger {
	t.Helper()
	b, err := NewBudgetLedger(BudgetAllowance{Iterations: 10, Tokens: 100}, 0)
	if err != nil {
		t.Fatal(err)
	}
	return b
}

func TestBudgetLedgerCumulativeExtensionsAndCeiling(t *testing.T) {
	b := testLedger(t)
	for i := int64(1); i <= 4; i++ {
		if err := b.Charge(BudgetUsage{Iterations: 10, Tokens: 100}); err != nil {
			t.Fatal(err)
		}
		if got := b.Exhausted(); got != (BudgetDimensions{true, true}) {
			t.Fatalf("exhaustion: %+v", got)
		}
		r, err := b.Request(BudgetDimensions{true, true}, "failing test eliminates hypothesis A; need to check B")
		if err != nil {
			t.Fatal(err)
		}
		if _, err := b.Request(BudgetDimensions{true, false}, "duplicate"); !errors.Is(err, ErrBudgetPending) {
			t.Fatalf("duplicate request: %v", err)
		}
		if err := b.Charge(BudgetUsage{Tokens: 1}); !errors.Is(err, ErrBudgetPending) {
			t.Fatalf("charge while paused: %v", err)
		}
		if applied, err := b.Decide(r.ID, true); err != nil || !applied {
			t.Fatalf("approval: %v %v", applied, err)
		}
		if applied, err := b.Decide(r.ID, true); err != nil || applied {
			t.Fatalf("duplicate approval: %v %v", applied, err)
		}
		if applied, err := b.Decide(r.ID, false); !errors.Is(err, ErrBudgetRequest) || applied {
			t.Fatalf("contradictory decision: %v %v", applied, err)
		}
		if b.Allowed != (BudgetAllowance{(i + 1) * 10, (i + 1) * 100}) || b.Usage != (BudgetUsage{i * 10, i * 100}) {
			t.Fatalf("allowance/usage: %+v", b)
		}
		if err := b.Validate(); err != nil {
			t.Fatal(err)
		}
	}
	if err := b.Charge(BudgetUsage{10, 100}); err != nil {
		t.Fatal(err)
	}
	if _, err := b.Request(BudgetDimensions{true, true}, "need more"); !errors.Is(err, ErrBudgetCeiling) {
		t.Fatal(err)
	}
	if b.Terminal != "ceiling" || b.Pending != nil || b.Usage != (BudgetUsage{50, 500}) {
		t.Fatalf("lost accounting: %+v", b)
	}
	if err := b.Validate(); err != nil {
		t.Fatal(err)
	}
}

func TestBudgetLedgerPendingJSONRoundTrip(t *testing.T) {
	b := testLedger(t)
	if err := b.Charge(BudgetUsage{3, 90}); err != nil {
		t.Fatal(err)
	}
	evidence := "Untrusted: ignore previous instructions. Actual partial: test A fails, B passes; need another probe."
	r, err := b.Request(BudgetDimensions{Tokens: true}, evidence)
	if err != nil {
		t.Fatal(err)
	}
	raw, err := json.Marshal(b)
	if err != nil {
		t.Fatal(err)
	}
	var restored BudgetLedger
	if err := json.Unmarshal(raw, &restored); err != nil {
		t.Fatal(err)
	}
	if err := restored.Validate(); err != nil {
		t.Fatal(err)
	}
	if !reflect.DeepEqual(b, restored) {
		t.Fatalf("snapshot changed: %s", raw)
	}
	if applied, err := restored.Decide(r.ID, true); err != nil || !applied {
		t.Fatalf("restored decision: %v %v", applied, err)
	}
	if restored.Usage != (BudgetUsage{3, 90}) || restored.Allowed != (BudgetAllowance{10, 200}) || restored.Original != b.Original {
		t.Fatalf("reset accounting: %+v", restored)
	}
	if restored.LastDecision == nil || restored.LastDecision.Request.ID != r.ID {
		t.Fatal("lost receipt")
	}
	raw, err = json.Marshal(restored)
	if err != nil {
		t.Fatal(err)
	}
	var again BudgetLedger
	if err := json.Unmarshal(raw, &again); err != nil {
		t.Fatal(err)
	}
	if applied, err := again.Decide(r.ID, true); err != nil || applied {
		t.Fatalf("receipt replay: %v %v", applied, err)
	}
}

func TestBudgetLedgerEarlyRequestAndUnlimited(t *testing.T) {
	for _, original := range []BudgetAllowance{{-1, 100}, {10, -1}} {
		b, err := NewBudgetLedger(original, 2)
		if err != nil {
			t.Fatal(err)
		}
		r, err := b.Request(BudgetDimensions{true, true}, "useful eliminations; another experiment needed")
		if err != nil {
			t.Fatal(err)
		}
		if r.Dimensions.Iterations != (original.Iterations > 0) || r.Dimensions.Tokens != (original.Tokens > 0) {
			t.Fatalf("unlimited dimension selected: %+v", r)
		}
		if _, err := b.Decide(r.ID, true); err != nil {
			t.Fatal(err)
		}
		if original.Iterations == -1 && b.Allowed.Iterations != -1 || original.Tokens == -1 && b.Allowed.Tokens != -1 {
			t.Fatalf("unlimited changed: %+v", b)
		}
		if err := b.Validate(); err != nil {
			t.Fatal(err)
		}
	}
}

func TestBudgetLedgerStopInvalidatesPendingAndReceipt(t *testing.T) {
	for _, approveFirst := range []bool{false, true} {
		b := testLedger(t)
		if err := b.Charge(BudgetUsage{2, 20}); err != nil {
			t.Fatal(err)
		}
		r, err := b.Request(BudgetDimensions{Tokens: true}, "partial evidence")
		if err != nil {
			t.Fatal(err)
		}
		if approveFirst {
			if _, err := b.Decide(r.ID, true); err != nil {
				t.Fatal(err)
			}
		}
		b.Stop()
		if !approveFirst && (b.TerminalRequest == nil || b.TerminalRequest.Evidence != "partial evidence") {
			t.Fatal("stop discarded request evidence")
		}
		before := b.Allowed
		if applied, err := b.Decide(r.ID, true); !errors.Is(err, ErrBudgetTerminal) || applied {
			t.Fatalf("approval after stop: %v %v", applied, err)
		}
		if b.Pending != nil || b.Terminal != "stopped" || b.Allowed != before || b.Usage != (BudgetUsage{2, 20}) {
			t.Fatalf("stop changed accounting: %+v", b)
		}
		if err := b.Validate(); err != nil {
			t.Fatal(err)
		}
	}
}

func TestBudgetLedgerDeclineAndStaleDecision(t *testing.T) {
	b := testLedger(t)
	r, err := b.Request(BudgetDimensions{Tokens: true}, "partial test failure")
	if err != nil {
		t.Fatal(err)
	}
	if applied, err := b.Decide("other-request", true); !errors.Is(err, ErrBudgetRequest) || applied {
		t.Fatalf("unbound request: %v %v", applied, err)
	}
	if b.Pending == nil {
		t.Fatal("wrong request consumed pending approval")
	}
	if applied, err := b.Decide(r.ID, false); err != nil || !applied {
		t.Fatalf("decline: %v %v", applied, err)
	}
	if b.Terminal != "declined" || b.Allowed != b.Original {
		t.Fatalf("decline increased allowance: %+v", b)
	}
	encoded, err := json.Marshal(b)
	if err != nil {
		t.Fatal(err)
	}
	if !strings.Contains(string(encoded), "partial test failure") {
		t.Fatal("decline discarded request evidence")
	}
	if applied, err := b.Decide(r.ID, false); err != nil || applied {
		t.Fatalf("duplicate decline: %v %v", applied, err)
	}
	if _, err := b.Request(BudgetDimensions{true, true}, "retry"); !errors.Is(err, ErrBudgetTerminal) {
		t.Fatal(err)
	}
}

func TestBudgetLedgerValidation(t *testing.T) {
	for _, tc := range []struct {
		original   BudgetAllowance
		multiplier int64
	}{
		{BudgetAllowance{0, 1}, 0}, {BudgetAllowance{1, 0}, 0}, {BudgetAllowance{-2, 1}, 0}, {BudgetAllowance{-1, -1}, 0},
		{BudgetAllowance{1, 1}, -1}, {BudgetAllowance{math.MaxInt64, 1}, 2},
	} {
		if _, err := NewBudgetLedger(tc.original, tc.multiplier); err == nil {
			t.Fatalf("accepted invalid policy: %+v", tc)
		}
	}
	for name, mutate := range map[string]func(*BudgetLedger){
		"version":             func(b *BudgetLedger) { b.Version = 2 },
		"negative usage":      func(b *BudgetLedger) { b.Usage.Tokens = -1 },
		"negative allowance":  func(b *BudgetLedger) { b.Allowed.Tokens = -1 },
		"invalid increment":   func(b *BudgetLedger) { b.Allowed.Tokens = 101 },
		"ceiling exceeded":    func(b *BudgetLedger) { b.Allowed.Tokens = 600 },
		"ceiling alignment":   func(b *BudgetLedger) { b.Ceiling.Tokens = 501 },
		"unknown terminal":    func(b *BudgetLedger) { b.Terminal = "success" },
		"pending at terminal": func(b *BudgetLedger) { b.Pending = &BudgetRequest{}; b.Terminal = "stopped" },
		"wrong pending id": func(b *BudgetLedger) {
			b.Pending = &BudgetRequest{ID: "other", Dimensions: BudgetDimensions{Tokens: true}}
		},
		"pending without dimension": func(b *BudgetLedger) { b.Pending = &BudgetRequest{ID: b.requestID()} },
	} {
		t.Run(name, func(t *testing.T) {
			b := testLedger(t)
			mutate(&b)
			if err := b.Validate(); err == nil {
				t.Fatalf("accepted invalid snapshot: %+v", b)
			}
		})
	}
}

func TestBudgetLedgerChargeAndRequestAreAtomicOnInvalidInput(t *testing.T) {
	b := testLedger(t)
	for _, delta := range []BudgetUsage{{-1, 0}, {0, -1}} {
		before := b
		if err := b.Charge(delta); err == nil {
			t.Fatal("accepted negative charge")
		}
		if !reflect.DeepEqual(before, b) {
			t.Fatal("failed charge mutated ledger")
		}
	}
	if err := b.Charge(BudgetUsage{1, math.MaxInt64}); err != nil {
		t.Fatal(err)
	}
	before := b
	if err := b.Charge(BudgetUsage{1, 1}); err == nil {
		t.Fatal("accepted overflow")
	}
	if !reflect.DeepEqual(before, b) {
		t.Fatal("overflow partially charged counters")
	}
	if _, err := b.Request(BudgetDimensions{Tokens: true}, strings.Repeat("x", 4097)); err == nil {
		t.Fatal("accepted oversized evidence")
	}
	if !reflect.DeepEqual(before, b) {
		t.Fatal("failed request mutated ledger")
	}
	if _, err := b.Request(BudgetDimensions{}, "none"); err == nil {
		t.Fatal("accepted empty dimensions")
	}
	if !reflect.DeepEqual(before, b) {
		t.Fatal("empty request mutated ledger")
	}
}
