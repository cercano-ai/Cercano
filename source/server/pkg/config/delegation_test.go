package config

import (
	"gopkg.in/yaml.v3"
	"reflect"
	"testing"
)

func TestDelegationDefaultsAndPrecedence(t *testing.T) {
	for _, def := range TaskDefinitions() {
		for _, q := range []CostTier{CostEconomy, CostStandard, CostPremium} {
			got, err := (DelegationConfig{}).Resolve(def.Task, q, DelegationBudget{})
			want := DelegationBudget{200, q.DispatchTokenBudget()}
			if def.Task == TaskImplementation || def.Task == TaskInvestigation {
				want = DelegationBudget{500, 25000000}
			}
			if err != nil || got != want {
				t.Fatalf("%s %s: %v %v want %v", def.Task, q, got, err, want)
			}
		}
	}
	c := DelegationConfig{Global: DelegationBudget{100, 1234}, Classes: map[Task]DelegationBudget{TaskImplementation: {300, 0}}}
	got, err := c.Resolve(TaskImplementation, CostEconomy, DelegationBudget{0, -1})
	if err != nil || got != (DelegationBudget{300, -1}) {
		t.Fatalf("precedence: %v %v", got, err)
	}
	got, err = c.Resolve(TaskImplementation, CostEconomy, DelegationBudget{400, 0})
	if err != nil || got != (DelegationBudget{400, 1234}) {
		t.Fatalf("inherit: %v %v", got, err)
	}
}

func TestDelegationValidationAndRoundTrip(t *testing.T) {
	for _, c := range []DelegationConfig{
		{Global: DelegationBudget{-2, 1}}, {Global: DelegationBudget{1, -2}},
		{Global: DelegationBudget{-1, -1}},
		{Global: DelegationBudget{-1, 0}, Classes: map[Task]DelegationBudget{TaskInvestigation: {0, -1}}},
		{Classes: map[Task]DelegationBudget{"typo": {1, 1}}},
	} {
		if c.Validate() == nil {
			t.Fatalf("accepted invalid %+v", c)
		}
	}
	c := Config{Delegation: DelegationConfig{Global: DelegationBudget{-1, 1234}, Classes: map[Task]DelegationBudget{TaskImplementation: {500, -1}}}}
	b, err := yaml.Marshal(c)
	if err != nil {
		t.Fatal(err)
	}
	var round Config
	if err = yaml.Unmarshal(b, &round); err != nil {
		t.Fatal(err)
	}
	if !reflect.DeepEqual(c.Delegation, round.Delegation) {
		t.Fatalf("round trip: %+v", round.Delegation)
	}
	if err = round.Delegation.Validate(); err != nil {
		t.Fatal(err)
	}
	for _, o := range []DelegationBudget{{-2, 1}, {1, -2}, {-1, -1}} {
		if _, err = (DelegationConfig{}).Resolve(TaskImplementation, CostStandard, o); err == nil {
			t.Fatalf("accepted override %v", o)
		}
	}
}
