package main

import (
	"testing"

	"cercano/source/server/pkg/config"
)

func TestShouldWarnCloudRebuildFailure(t *testing.T) {
	tests := []struct {
		name string
		cfg  config.Config
		want bool
	}{
		{
			name: "no active profile configured — failure is not actionable",
			cfg:  config.Config{},
			want: false,
		},
		{
			name: "active profile exists — rebuild failure is actionable",
			cfg:  config.Config{ActiveCloudProfile: "anthropic"},
			want: true,
		},
		{
			name: "whitespace-only active profile counts as unconfigured",
			cfg:  config.Config{ActiveCloudProfile: "   "},
			want: false,
		},
	}

	for _, tt := range tests {
		t.Run(tt.name, func(t *testing.T) {
			if got := shouldWarnCloudRebuildFailure(tt.cfg); got != tt.want {
				t.Fatalf("shouldWarnCloudRebuildFailure(%+v) = %v, want %v", tt.cfg, got, tt.want)
			}
		})
	}
}
