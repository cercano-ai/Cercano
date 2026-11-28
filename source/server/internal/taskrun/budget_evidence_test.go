package taskrun

import (
	"encoding/json"
	"errors"
	"strings"
	"testing"
)

func TestBudgetLedgerCeilingRetainsEvidence(t *testing.T) {
	b, err := NewBudgetLedger(BudgetAllowance{Iterations: 2, Tokens: 20}, 1)
	if err != nil {
		t.Fatal(err)
	}
	_, err = b.Request(BudgetDimensions{Iterations: true}, "partial result at ceiling")
	if !errors.Is(err, ErrBudgetCeiling) {
		t.Fatalf("got %v", err)
	}
	data, err := json.Marshal(b)
	if err != nil {
		t.Fatal(err)
	}
	if !strings.Contains(string(data), "partial result at ceiling") {
		t.Fatal("ceiling discarded request evidence")
	}
}
