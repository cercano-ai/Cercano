package config

import (
	"fmt"
	"math"
)

// DelegationBudget controls independent dimensions. Zero inherits; -1 disables
// one dimension. Both dimensions may never resolve to unlimited.
type DelegationBudget struct {
	MaxIterations int `yaml:"max_iterations,omitempty" json:"max_iterations,omitempty"`
	TokenBudget   int `yaml:"token_budget,omitempty" json:"token_budget,omitempty"`
}

// DelegationExtensions is saved host policy, never model-supplied authority.
type DelegationExtensions struct {
	Enabled            bool  `yaml:"enabled,omitempty"`
	LifetimeMultiplier int64 `yaml:"lifetime_multiplier,omitempty"`
}

func (e DelegationExtensions) Multiplier() int64 {
	if e.LifetimeMultiplier == 0 {
		return 5
	}
	return e.LifetimeMultiplier
}

type DelegationConfig struct {
	Extensions DelegationExtensions      `yaml:"extensions,omitempty"`
	Global     DelegationBudget          `yaml:"global,omitempty"`
	Classes    map[Task]DelegationBudget `yaml:"classes,omitempty"`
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
	if c.Extensions.Multiplier() < 1 {
		return fmt.Errorf("delegation.extensions.lifetime_multiplier must be positive (zero selects default 5)")
	}
	for task := range c.Classes {
		if !ValidTask(task) {
			return fmt.Errorf("unknown delegation class %q", task)
		}
	}
	for _, def := range TaskDefinitions() {
		if b, err := c.Resolve(def.Task, def.Default.Quality, DelegationBudget{}); err != nil {
			return fmt.Errorf("delegation %s: %w", def.Task, err)
		} else {
			for _, n := range []int{b.MaxIterations, b.TokenBudget} {
				if n > 0 && int64(n) > math.MaxInt64/c.Extensions.Multiplier() {
					return fmt.Errorf("delegation %s extension lifetime ceiling overflows", def.Task)
				}
			}
		}
	}
	return nil
}
