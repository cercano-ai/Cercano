package config

import "fmt"

// DelegationBudget controls independent dimensions. Zero inherits; -1 disables
// one dimension. Both dimensions may never resolve to unlimited.
type DelegationBudget struct {
	MaxIterations int `yaml:"max_iterations,omitempty" json:"max_iterations,omitempty"`
	TokenBudget   int `yaml:"token_budget,omitempty" json:"token_budget,omitempty"`
}

type DelegationConfig struct {
	Global  DelegationBudget          `yaml:"global,omitempty"`
	Classes map[Task]DelegationBudget `yaml:"classes,omitempty"`
}

// Resolve applies per-field trusted override > class > global > built-ins.
// It retains -1; adapters translate that sentinel only at the loop boundary.
func (c DelegationConfig) Resolve(task Task, quality CostTier, override DelegationBudget) (DelegationBudget, error) {
	b := DelegationBudget{200, quality.DispatchTokenBudget()}
	if task == TaskInvestigation || task == TaskImplementation {
		b = DelegationBudget{500, 25_000_000}
	}
	for _, layer := range []DelegationBudget{c.Global, c.Classes[task], override} {
		if layer.MaxIterations < -1 || layer.TokenBudget < -1 {
			return DelegationBudget{}, fmt.Errorf("delegation budgets must be -1 or non-negative")
		}
		if layer.MaxIterations != 0 {
			b.MaxIterations = layer.MaxIterations
		}
		if layer.TokenBudget != 0 {
			b.TokenBudget = layer.TokenBudget
		}
	}
	if b.MaxIterations == -1 && b.TokenBudget == -1 {
		return DelegationBudget{}, fmt.Errorf("delegation must retain at least one cap")
	}
	return b, nil
}

func (c DelegationConfig) Validate() error {
	for task := range c.Classes {
		if !ValidTask(task) {
			return fmt.Errorf("unknown delegation class %q", task)
		}
	}
	for _, def := range TaskDefinitions() {
		if _, err := c.Resolve(def.Task, def.Default.Quality, DelegationBudget{}); err != nil {
			return fmt.Errorf("delegation %s: %w", def.Task, err)
		}
	}
	return nil
}
