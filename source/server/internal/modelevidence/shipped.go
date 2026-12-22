package modelevidence

import (
	"strings"

	"cercano/source/server/internal/modelmetadata"
)

// shippedEvidence is the curated knowledge Cercano ships about model families
// it has verified, keyed on identity rather than on the model name alone.
//
// This exists so that tightening image routing does not silently withdraw
// vision from providers where it demonstrably works today. Before this
// package, cloudfactory marked every OpenAI-compatible transport
// SupportsVision=true; that flag was wrong as *model* evidence but it was not
// wrong about Anthropic and OpenAI's current multimodal families. Those stay
// supported here, on the record, instead of regressing to "unknown".
//
// Entries are affirmative or explicitly negative. A family absent from this
// table is unknown, not unsupported.
// Shipped knowledge covers vision and temperature acceptance (see
// ShippedTemperature). It deliberately supplies no context
// capacity, because the conventional per-family window is a heuristic on the
// model NAME and a provider that publishes a real number must win over it.
// Concretely: DeepInfra serves Qwen/Qwen3.8-2.4T-A95B with a 256K window, while
// the family table matches "qwen" and answers 128K. Consulting the family table
// here would have silently overridden the provider's own figure.
//
// Returning zero capacity is not a loss of information: callers already fall
// back to contextmeter for anything this resolver does not know, so vendors
// without an index behave exactly as before.
func shippedEvidence(id modelmetadata.Identity) modelmetadata.Evidence {
	return modelmetadata.Evidence{Vision: shippedVision(id), Temperature: ShippedTemperature(id), MaxOutputTokens: ShippedMaxOutputTokens(id)}
}

// shippedClaudeMaxOutputTokens is a deliberately conservative fixed output cap
// for Claude models served by the native Anthropic API. Anthropic's model
// overview (https://platform.claude.com/docs/en/models/overview, checked
// 2026-12-22) documents a 128K-token maximum output for every current Claude
// model, including each ID in temperatureUnsupportedClaude except
// claude-mythos-preview, which has no published page and is deprecated; the
// fixed vendor value still covers it. This is NOT a per-model capacity claim
// and never a live model-list lookup — see docs/agent/model-default-updates.md.
const shippedClaudeMaxOutputTokens = 32000

// shippedDeepInfraMaxOutputTokens lists the exact DeepInfra model IDs
// (lowercased) that get an output cap above the 8192 default.
//
// These models think before they answer, and thinking counts against the
// output limit. At 8192, 55 of 363 recorded December 2026 sub-agent tasks on
// these two IDs stopped at the output limit with no tool call. In 49 of the
// 55 the reply was thinking only, with no answer. A live replay on 2026-12-22
// reproduced the cut-off at 8192 and completed the same request at 32768.
//
// 32768 is a deliberately conservative value, far below what DeepInfra
// publishes for each ID (https://api.deepinfra.com/models/<id>, checked
// 2026-12-22: max_output_tokens 131072 for GLM-5.3 and 1048576 for
// GLM-5.3-Flash). It is the only larger value that was tested. Add an ID here
// only with both a published provider limit and recorded evidence that the
// default is too small. See docs/agent/model-default-updates.md.
var shippedDeepInfraMaxOutputTokens = map[string]int{
	"zai-org/glm-5.3":       32768,
	"zai-org/glm-5.3-flash": 32768,
}

// ShippedMaxOutputTokens reports the model's known maximum supported OUTPUT
// tokens, from shipped vendor evidence only. Zero means unknown. It is
// exported for the worker, which recomputes shipped-only facts locally instead
// of carrying them in the host snapshot (see modelmetadata.Evidence).
//
// Matching requires the recognized endpoint AND the model: a Claude model name
// on the Anthropic endpoint, or an exact listed ID on the DeepInfra endpoint.
// A third-party gateway serving a model with the same name carries none of
// those guarantees and stays unknown, exactly like shippedVision.
func ShippedMaxOutputTokens(id modelmetadata.Identity) int {
	m := strings.ToLower(strings.TrimSpace(id.Model))
	if m == "" {
		return 0
	}
	if vendorOf(id) == vendorAnthropic && strings.Contains(m, "claude") {
		return shippedClaudeMaxOutputTokens
	}
	if catalogSourceForHost(id.BaseURL) == "deepinfra" {
		return shippedDeepInfraMaxOutputTokens[m]
	}
	return 0
}

// temperatureUnsupportedClaude lists the exact Claude API IDs that Anthropic
// documents as returning a 400 for a non-default `temperature` on every
// request, with or without thinking. Source, checked 2026-11-30:
// https://platform.claude.com/docs/en/build-with-claude/thinking.md
// ("Sampling parameters"), with IDs from
// https://platform.claude.com/docs/en/about-claude/model-deprecations.md
//
// Add an ID here only from provider documentation. See
// docs/agent/model-default-updates.md.
var temperatureUnsupportedClaude = map[string]bool{
	"claude-fable-5-2":      true,
	"claude-fable-5-1":      true,
	"claude-fable-5":        true,
	"claude-mythos-5-2":     true,
	"claude-mythos-5-1":     true,
	"claude-mythos-5":       true,
	"claude-mythos-preview": true,
	"claude-opus-5-5":       true,
	"claude-opus-5":         true,
	"claude-opus-4-8":       true,
	"claude-opus-4-7":       true,
	"claude-sonnet-5-5":     true,
	"claude-sonnet-5":       true,
	"claude-haiku-5-5":      true,
}

// ShippedTemperature reports whether a verified model accepts an explicit
// temperature. It is exported for provider adapters, which decide at send
// time: failover can deliver a request built for one model to another, so the
// place that builds the request cannot make this decision.
//
// Matching is on the exact normalized ID within the recognized vendor. Unknown
// is not a statement that temperature works. An adapter still sends the value
// for an unknown model and must recover if the provider rejects it.
func ShippedTemperature(id modelmetadata.Identity) modelmetadata.Temperature {
	m := strings.ToLower(strings.TrimSpace(id.Model))
	if m == "" {
		return modelmetadata.TemperatureUnknown
	}
	switch vendorOf(id) {
	case vendorAnthropic:
		if temperatureUnsupportedClaude[m] {
			return modelmetadata.TemperatureUnsupported
		}
	case vendorOpenAI:
		// The guide covers the OpenAI API. The ChatGPT subscription backend is
		// a different endpoint with no published statement, so it stays unknown.
		if id.Route != "chatgpt" && temperatureUnsupportedOpenAI[m] {
			return modelmetadata.TemperatureUnsupported
		}
	}
	return modelmetadata.TemperatureUnknown
}

// temperatureUnsupportedOpenAI lists the exact OpenAI API IDs whose migration
// guide says to omit `temperature` from Responses and Chat Completions
// requests. Source, checked 2026-11-30:
// https://developers.openai.com/api/docs/guides/latest-model.md
// ("Update API and model parameters"). The guide names only these two IDs.
var temperatureUnsupportedOpenAI = map[string]bool{
	"gpt-6.2-astra": true,
	"gpt-6.2-sol":   true,
}

// shippedVision reports image-input capability for verified families.
//
// Matching is on model-name family within a recognized vendor host. The host
// check matters: an arbitrary gateway can serve a model called "gpt-4o" that
// is not OpenAI's, and inheriting OpenAI's capability for it would be exactly
// the unfounded inference this effort removes.
func shippedVision(id modelmetadata.Identity) modelmetadata.Vision {
	m := strings.ToLower(strings.TrimSpace(id.Model))
	if m == "" {
		return modelmetadata.VisionUnknown
	}
	switch vendorOf(id) {
	case vendorAnthropic:
		// Claude 3 and later are multimodal across Opus/Sonnet/Haiku.
		if strings.Contains(m, "claude") {
			return modelmetadata.VisionSupported
		}
	case vendorOpenAI:
		// OpenAI's Codex model registry lists image input for this exact slug.
		// This is subscription capability evidence, not account access or limits.
		// See docs/agent/model-default-updates.md for the pinned source.
		if id.Route == "chatgpt" && m == "gpt-6.3-astra" {
			return modelmetadata.VisionSupported
		}
		switch {
		// Text-only OpenAI models we can state negatively with confidence.
		case strings.Contains(m, "gpt-3.5"), strings.Contains(m, "text-embedding"):
			return modelmetadata.VisionUnsupported
		case strings.Contains(m, "gpt-4o"), strings.Contains(m, "gpt-4.1"),
			strings.Contains(m, "gpt-5"), m == "gpt-6-astra",
			// OpenAI release notes (2026-10-26 / 2026-11-17) document
			// image input for Terra, Sol and Astra; keep these exact IDs.
			m == "gpt-6.1-terra", m == "gpt-6.2-sol", m == "gpt-6.2-astra",
			strings.Contains(m, "o3"), strings.Contains(m, "o4"):
			return modelmetadata.VisionSupported
		}
	case vendorGemini:
		if strings.Contains(m, "gemini") {
			return modelmetadata.VisionSupported
		}
	}
	return modelmetadata.VisionUnknown
}

type vendor int

const (
	vendorUnknown vendor = iota
	vendorAnthropic
	vendorOpenAI
	vendorGemini
)

// vendorOf identifies the vendor from the identity's endpoint, falling back to
// the provider name for routes that carry no base URL (Anthropic's
// subscription route, for example, uses the SDK default endpoint).
func vendorOf(id modelmetadata.Identity) vendor {
	host := hostOf(id.BaseURL)
	switch {
	case strings.Contains(host, "anthropic.com"):
		return vendorAnthropic
	case strings.Contains(host, "openai.com"):
		return vendorOpenAI
	case strings.Contains(host, "googleapis.com"):
		return vendorGemini
	}
	if host != "" {
		// A third-party gateway. Its model names may collide with vendor names
		// but carry none of the vendor's guarantees.
		return vendorUnknown
	}
	switch strings.ToLower(strings.TrimSpace(id.Provider)) {
	case "anthropic":
		return vendorAnthropic
	case "openai":
		return vendorOpenAI
	case "gemini", "google":
		return vendorGemini
	}
	return vendorUnknown
}
