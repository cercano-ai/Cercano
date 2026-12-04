// Package cloudfactory builds an inference.Provider from a cloud profile. It is the
// single extension point for new wire-format flavors: each later sub-project
// adds one case.
package cloudfactory

import (
	"cercano/source/server/internal/secrets"
	"fmt"
	"net/http"
	"net/url"
	"strings"

	"cercano/source/server/internal/inference"
	"cercano/source/server/internal/llm/anthropic"
	"cercano/source/server/internal/llm/bedrock"
	"cercano/source/server/internal/llm/openai"
	"cercano/source/server/internal/llm/responses"
	"cercano/source/server/pkg/config"
)

const (
	FlavorMessages        = "messages"
	FlavorChatCompletions = "chat_completions"
	FlavorResponses       = "responses"
	FlavorBedrock         = "bedrock"
)

// RouteChatGPT re-exports the responses package's ChatGPT subscription route
// value so callers select it without importing responses directly.
const RouteChatGPT = responses.RouteChatGPT

// RouteSubscription re-exports the anthropic package's Claude Max/Pro
// subscription route value (messages flavor).
const RouteSubscription = anthropic.RouteSubscription

// Options carries optional dependencies for routes that need more than a
// static API key — the subscription auth flows, which authenticate with a
// refreshing token source over the keychain instead of a key.
type Options struct {
	// AnthropicBaseTransport is an optional invocation-local Messages wire dependency.
	AnthropicBaseTransport http.RoundTripper
	OpenAIBaseTransport    http.RoundTripper
	// Credentials enables bounded coordinated Responses attempt admission.
	// ChatGPT subscription additionally requires an atomic snapshot token source.
	Credentials secrets.RequestCredentials
	// TokenSource supplies refreshing ChatGPT subscription bearers for the
	// responses flavor's chatgpt route.
	TokenSource responses.TokenSource
	// AnthropicTokenSource supplies refreshing Claude subscription bearers for
	// the messages flavor's subscription route.
	AnthropicTokenSource anthropic.TokenSource
	// ModelSupportsVision reports CONFIRMED image-input capability for the
	// profile's model. It exists because the OpenAI-compatible flavors serve
	// arbitrary models behind an identical wire protocol: the transport can
	// always encode an image, but whether the model on the other end can read
	// one is a property of the model, not the protocol.
	//
	// Nil means unconfirmed, which reports no vision capability. That is the
	// conservative direction — a text-only model receives text rather than
	// image blocks it cannot interpret. Flavors bound to a single vendor whose
	// current families are all multimodal (Anthropic messages, Bedrock) keep
	// their fixed answer and do not consult this.
	ModelSupportsVision func(model string) bool
}

// visionConfirmed reports whether opts affirm image support for the model.
func visionConfirmed(opts []Options, model string) bool {
	if len(opts) == 0 || opts[0].ModelSupportsVision == nil {
		return false
	}
	return opts[0].ModelSupportsVision(model)
}

// visionPredicate exposes the per-model vision oracle to clients that serve
// arbitrary models behind one endpoint, so their per-request image-strip gate
// can decide on the model actually used for the request (a tier-resolved
// image model can differ from the profile's chat model). Nil when no oracle
// is configured; clients then keep their static flag.
func visionPredicate(opts []Options) func(model string) bool {
	if len(opts) == 0 || opts[0].ModelSupportsVision == nil {
		return nil
	}
	return opts[0].ModelSupportsVision
}

// ValidateFlavor checks static configuration without entering credential or
// provider dependencies. Credential admission must not mask an invalid route.
func ValidateFlavor(flavor string) error {
	switch flavor {
	case FlavorMessages, FlavorChatCompletions, FlavorResponses, FlavorBedrock:
		return nil
	default:
		return fmt.Errorf("flavor %q not yet supported", flavor)
	}
}

// BuildCloudProvider maps a profile (+ its key) to an inference.Provider.
func BuildCloudProvider(p config.CloudProfile, apiKey string, opts ...Options) (inference.Provider, error) {
	if err := acceptanceProfile(p); err != nil {
		return nil, err
	}
	if err := ValidateFlavor(p.Flavor); err != nil {
		return nil, err
	}
	if err := secrets.CheckAllowed(); err != nil {
		return nil, err
	}
	if p.Flavor == FlavorChatCompletions && p.Backend == "" {
		endpoint, _ := url.Parse(p.BaseURL)
		if p.Provider == "mistral" || (endpoint != nil && endpoint.User == nil && strings.EqualFold(endpoint.Hostname(), "api.mistral.ai")) {
			p.Backend = "mistral"
		}
	}
	if len(opts) > 0 && opts[0].Credentials != nil {
		if p.Flavor == FlavorChatCompletions && p.Name != "" && p.Route == "" && opts[0].TokenSource == nil && opts[0].AnthropicTokenSource == nil {
			return openai.NewClient(openai.Config{BaseURL: p.BaseURL, Model: p.Model, Backend: p.Backend, AccountingProfile: p.Name, Credentials: opts[0].Credentials, CredentialProfile: p.Name, BaseTransport: opts[0].OpenAIBaseTransport, SupportsVision: visionConfirmed(opts, p.Model), ModelSupportsVision: visionPredicate(opts)}), nil
		}

		if p.Flavor == FlavorMessages && p.Name != "" && (p.Route == "" || p.Route == "direct") && opts[0].TokenSource == nil && opts[0].AnthropicTokenSource == nil {
			return anthropic.NewClient(anthropic.Config{BaseURL: p.BaseURL, Model: p.Model, Route: p.Route, Credentials: opts[0].Credentials, CredentialProfile: p.Name, BaseTransport: opts[0].AnthropicBaseTransport}), nil
		}
		if p.Flavor == FlavorMessages && p.Name != "" && p.Route == RouteSubscription && opts[0].TokenSource == nil {
			source, ok := opts[0].AnthropicTokenSource.(anthropic.SubscriptionCredentials)
			if !ok || source.CredentialProfile() != p.Name {
				return nil, fmt.Errorf("coordinated subscription source required")
			}
			// Keep subscription endpoint pinned to the SDK default, never profile BaseURL.
			return anthropic.NewClient(anthropic.Config{Model: p.Model, Route: p.Route, TokenSource: opts[0].AnthropicTokenSource, Credentials: opts[0].Credentials, CredentialProfile: p.Name, BaseTransport: opts[0].AnthropicBaseTransport}), nil
		}
		subscription := false
		if source, ok := opts[0].TokenSource.(responses.SubscriptionCredentials); ok {
			subscription = p.Route == responses.RouteChatGPT && source.CredentialProfile() == p.Name
		}
		if p.Flavor != FlavorResponses || p.Name == "" || opts[0].AnthropicTokenSource != nil || (!subscription && (p.Route != "" || opts[0].TokenSource != nil)) {
			return nil, fmt.Errorf("coordinated credential route unsupported")
		}
		return responses.NewClient(responses.Config{BaseURL: p.BaseURL, Model: p.Model, Route: p.Route, TokenSource: opts[0].TokenSource, AccountingProfile: p.Name, Credentials: opts[0].Credentials, CredentialProfile: p.Name, SupportsVision: visionConfirmed(opts, p.Model)}), nil
	}
	switch p.Flavor {
	case FlavorMessages:
		var base http.RoundTripper
		if len(opts) > 0 {
			base = opts[0].AnthropicBaseTransport
		}
		if p.Route == RouteSubscription {
			var ts anthropic.TokenSource
			if len(opts) > 0 {
				ts = opts[0].AnthropicTokenSource
			}
			if ts == nil {
				return nil, fmt.Errorf("messages route %q requires a token source", p.Route)
			}
			// Subscription pins api.anthropic.com; ignore any profile BaseURL
			// (a migrated Meridian profile may still carry the old proxy URL).
			return anthropic.NewClient(anthropic.Config{Model: p.Model, Route: p.Route, TokenSource: ts, BaseTransport: base}), nil
		}
		return anthropic.NewClient(anthropic.Config{
			BaseTransport: base,
			BaseURL:       p.BaseURL,
			APIKey:        apiKey,
			Model:         p.Model,
			Route:         p.Route,
		}), nil
	case FlavorChatCompletions:
		if p.Backend == "" {
			endpoint, _ := url.Parse(p.BaseURL)
			if p.Provider == "mistral" || (endpoint != nil && endpoint.User == nil && strings.EqualFold(endpoint.Hostname(), "api.mistral.ai")) {
				p.Backend = "mistral"
			}
		}
		return openai.NewClient(openai.Config{BaseURL: p.BaseURL, APIKey: apiKey, Model: p.Model, Backend: p.Backend, AccountingProfile: p.Name, SupportsVision: visionConfirmed(opts, p.Model), ModelSupportsVision: visionPredicate(opts)}), nil
	case FlavorResponses:
		if p.Route == responses.RouteChatGPT {
			var ts responses.TokenSource
			if len(opts) > 0 {
				ts = opts[0].TokenSource
			}
			if ts == nil {
				return nil, fmt.Errorf("responses route %q requires a token source", p.Route)
			}
			return responses.NewClient(responses.Config{Model: p.Model, Route: p.Route, TokenSource: ts, AccountingProfile: p.Name, SupportsVision: visionConfirmed(opts, p.Model)}), nil
		}
		return responses.NewClient(responses.Config{BaseURL: p.BaseURL, APIKey: apiKey, Model: p.Model, AccountingProfile: p.Name, SupportsVision: visionConfirmed(opts, p.Model)}), nil
	case FlavorBedrock:
		return bedrock.NewClient(bedrock.Config{
			Region: p.Region, Model: p.Model, AWSProfile: p.AWSProfile, BaseURL: p.BaseURL,
		})
	default:
		return nil, fmt.Errorf("flavor %q not yet supported", p.Flavor)
	}
}

// IsSubscription identifies routes whose credentials are resolved lazily by
// the host credential service, not static API keys read during construction.
func IsSubscription(p config.CloudProfile) bool {
	return (p.Flavor == FlavorMessages && p.Route == RouteSubscription) || (p.Flavor == FlavorResponses && p.Route == RouteChatGPT)
}
