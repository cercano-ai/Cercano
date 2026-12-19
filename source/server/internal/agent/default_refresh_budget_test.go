package agent

import (
	"testing"

	"cercano/source/server/internal/contextmeter"
)

func TestRefreshedDefaultInputBudgets(t *testing.T) {
	for _, tc := range []struct {
		model     string
		window    int
		known     bool
		available int
	}{
		{"claude-haiku-5-5", 1_000_000, true, 891_808},
		{"claude-opus-5-5", 1_000_000, true, 891_808},
		{"claude-fable-5-2", 1_000_000, true, 891_808},
		// Conservative fallback where route capacity is unverified, not an advertised limit.
		{"gpt-6.1-terra", 128_000, false, 107_008},
		// User-approved provisional inheritance; not provider-verified capacity.
		{"gpt-6.2-sol", 1_050_000, true, 936_808},
		{"gpt-6.2-astra", 1_050_000, true, 936_808},
		{"gpt-6.3-astra", 1_050_000, true, 936_808},
		{"gpt-6.2-sol-preview", 128_000, false, 107_008},
		{"gpt-6.2-astra-unverified", 128_000, false, 107_008},
		{"gpt-6.3-astra-unverified", 128_000, false, 107_008},
		{"openai/gpt-6.3-astra", 128_000, false, 107_008},
	} {
		mw := contextmeter.ModelWindowFor(tc.model)
		budget := EstimateRequestBudget(RequestBudgetInput{ContextWindow: mw.Tokens, MaxTokens: 8192})
		available := budget.PromptBudget - budget.OutputReserve
		if mw.Tokens != tc.window || mw.Known != tc.known || available != tc.available {
			t.Errorf("%s: window=%+v available=%d, want %d/%v available=%d", tc.model, mw, available, tc.window, tc.known, tc.available)
		}
		t.Logf("%s: window=%d known=%v available input=%d (90%% safety, 8192 output reserve; before system/tools)", tc.model, mw.Tokens, mw.Known, available)
	}
}
