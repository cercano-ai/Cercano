package config

// CloudModelChoice is a built-in fallback suggestion, not a live account inventory.
type CloudModelChoice struct {
	ID          string
	DisplayName string
}

// ChatGPTPremiumModel is the shipped subscription recommendation, not an entitlement.
const ChatGPTPremiumModel = "gpt-6.3-astra"

// ChatGPTModelChoices lists shipped options to offer even when discovery does
// not return them. Share these suggestions with the enterprise catalog export.
func ChatGPTModelChoices() []CloudModelChoice {
	return []CloudModelChoice{{ID: ChatGPTPremiumModel, DisplayName: "GPT-6.3 Astra"}}
}

// ClaudeModelChoices is shared by the CLI and enterprise catalog export.
func ClaudeModelChoices() []CloudModelChoice {
	return []CloudModelChoice{
		{ID: "claude-fable-5-2", DisplayName: "Claude Fable 5.2 (most capable)"},
		{ID: "claude-opus-5-5", DisplayName: "Claude Opus 5.5 (latest)"},
		{ID: "claude-opus-4-7", DisplayName: "Claude Opus 4.7"},
		{ID: "claude-sonnet-4-6", DisplayName: "Claude Sonnet 4.6 (balanced)"},
		{ID: "claude-sonnet-4-5", DisplayName: "Claude Sonnet 4.5"},
		{ID: "claude-haiku-5-5", DisplayName: "Claude Haiku 5.5 (fastest)"},
	}
}
