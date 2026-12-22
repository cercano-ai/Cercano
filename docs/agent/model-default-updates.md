# Updating shipped model defaults

Treat a model refresh as a coordinated change, not a string replacement. Shipped
recommendations are not live account inventory or proof of serving capacity.

## Checklist

1. **Identify the route and exact ID.** Record official sources and date for each
   provider/API endpoint. Separate API IDs from subscription (ChatGPT/Codex or
   Claude subscription) IDs, aliases and display names. Confirm account, region,
   plan and rollout availability separately: a release announcement or catalog
   entry does not grant access. Keep API and subscription recommendations separate.
2. **Preserve explicit choices.** Change shipped defaults for new/unset selections,
   not saved user/profile/session overrides. Review resolution/merge precedence and
   add tests proving explicit overrides survive. Do not rewrite config/session
   files or restart an installed agent as part of a source update.
3. **Update the coordinated surfaces.** Review `source/server/pkg/config/config.go`
   (defaults and vendor cost tiers), `cloud_catalog.go` (fallback model choices),
   `tier_recommendations.yaml` (wizard suggestions), and their tests. Search the
   repository for both old and new IDs to catch setup, routing and UI fixtures.
   Fallback suggestions must not be presented as fetched account inventory.
   When provider defaults or model choices change, regenerate the catalog used by
   the enterprise editors. From `source/server`, run:

   ```sh
   go run ./cmd/export-enterprise-catalog
   go test ./internal/catalogexport -count=1
   ```

   Review `source/enterpriseapi/catalog/catalog.json` and commit the generated
   changes with the model update. Do not edit the snapshot by hand.

4. **Check vision and temperature independently.** Review
   `source/server/internal/modelevidence/shipped.go` and metadata tests. Image input,
   tools, reasoning and output modalities do not establish a context capacity.
   For each new ID, check the provider documentation for whether the model accepts
   an explicit `temperature`. If it does not, add the exact ID to the
   `temperatureUnsupported…` table for that vendor, with the source and date. See
   "Temperature evidence" below.
5. **Verify context AND output limits.** Use authoritative model/endpoint docs for
   the exact ID, not family resemblance, a pricing table, or a model-generated
   answer. Record total context, maximum output, units and any beta headers,
   tier/endpoint restrictions. Update narrow entries in
   `source/server/internal/contextmeter/tokenizer.go` with evidence or an explicitly
   user-approved provisional exception, labeled with its provenance and pending
   verification. Do not infer successor capacities by family resemblance; preserve
   conservative unknown-ID behavior outside exact approved entries.
6. **Check effective budget, not just the lookup.** Follow `ModelWindowFor` through
   `internal/modelwindow`, `internal/requestassembly`, and
   `internal/agent/budget.go`. Provider/concrete target windows take precedence;
   managed `llama_server` config is not serving-capacity evidence. A published
   window is not all available input: request accounting includes system, tools,
   messages and output reserve within a safety fraction (default 90%). With the
   normal 8,192 output reserve, a 128,000 fallback leaves 107,008 tokens before
   system/tools, versus 936,808 for a 1,050,000 window (including the provisional
   Sol/Astra entries below).
   Provider max-output limits and configured output reserve are separate; do not
   silently raise output requests to the provider maximum during a default refresh.
7. **Review provider compatibility.** Check Responses vs Chat Completions,
   Anthropic API vs subscription transport, tool continuation, streaming, images,
   reasoning parameters and any advertised headers. Retain provider overrides;
   do not infer one endpoint's capabilities from another or redesign providers
   just to add an exact capacity entry.
8. **Reproduce first, then test.** Add the smallest failing lookup/budget test before
   changing capacity. Assert tokens AND `Known`, normalized/runtime-prefixed IDs,
   unaffected legacy and unknown IDs, concrete provider precedence and effective
   input budgets. Run affected packages plus config/catalog/vision tests. Example:

   ```sh
   # From source/server; offline unit tests, no inference calls.
   go test ./internal/contextmeter ./internal/agent ./internal/modelwindow ./internal/requestassembly ./pkg/config ./internal/modelevidence -count=1
   ```

9. **Report verification gaps.** Passing unit tests prove local policy, not model
   availability or live tool/image compatibility. Record blocked docs and untested
   routes explicitly. No paid inference calls without approval. Review the diff,
   checkpoint the change on an isolated branch/worktree, and do not push/land
   unless requested.

## Temperature evidence (2026-11-30)

Some models reject an explicit `temperature` with HTTP 400. Sub-agents always
request temperature 0, so one missing entry can fail every sub-agent on a route.

**How it works.** `modelevidence.ShippedTemperature` answers supported,
unsupported or unknown for an exact model ID on a recognized vendor endpoint.
The provider adapter asks at send time and withholds the value only for
unsupported. The adapter decides, not the code that builds the request, because
failover can deliver a request built for one model to another provider. For an
unknown model the adapter sends the value. If the provider rejects it, the
adapter retries once without it and remembers the model. That retry covers
streaming and non-streaming calls in `internal/llm/anthropic` and
`internal/llm/responses`.

**Anthropic.** [Extended thinking, "Sampling parameters"](https://platform.claude.com/docs/en/build-with-claude/thinking.md)
says a non-default `temperature` returns a 400 on every request for these
models: Fable 5.2, 5.1 and 5; Mythos 5.2, 5.1, 5 and Preview; Opus 5.5, 5, 4.8
and 4.7; Sonnet 5.5 and 5; Haiku 5.5. Exact IDs come from the
[model deprecations page](https://platform.claude.com/docs/en/about-claude/model-deprecations.md).
The same page says API version `2026-10-21` rejects the parameter on every
model. Cercano does not send that version today, so older models stay unknown.

**OpenAI.** [Using GPT-6.2](https://developers.openai.com/api/docs/guides/latest-model.md)
says to omit `temperature` for `gpt-6.2-astra` and `gpt-6.2-sol` on Responses
and Chat Completions. The entry applies to the OpenAI API host only. The
ChatGPT subscription backend and third-party gateways stay unknown.

**Gaps.** `gpt-6.1-terra` is not named in that guide and stays unknown. The
Chat Completions adapter (`internal/llm/openai`) and the Bedrock adapter do not
read this table and have no retry. No live request verified these entries.

## Capacity evidence and unresolved refresh (2026-11-30)

[Anthropic model overview](https://platform.claude.com/docs/en/about-claude/models/overview)
was fetched on 2026-11-30. Its comparison table gives the exact Claude API IDs
`claude-haiku-5-5`, `claude-opus-5-5`, and `claude-fable-5-2` a **1M-token
context window** and **128K-token maximum output**, without a beta-context flag.
The context lookup now has exact 1,000,000-token entries for these three models;
this does not alter output caps/reserves or assert subscription-route capacity.
The pre-change lookup returned 200,000 with `Known=true` for all three; a failing
lookup regression reproduced that mismatch. Older/unlisted Claude names retain
the existing generic 200,000 policy (not fresh verification of every Claude ID).

The user explicitly approved **provisional 1,050,000-token windows** for the exact
IDs `gpt-6.2-sol` and `gpt-6.2-astra` on 2026-11-30, inherited from the existing
user-supplied `gpt-6.1-sol` and `gpt-6-astra` entries. **These numbers are NOT
provider verified.** `Known=true` means an explicit local capacity policy entry,
not independent confirmation of provider capacity. At 90% safety with an 8,192
output reserve, these entries allow **936,808 input tokens before system/tools**.
No output limit/reserve was changed. Exact matches include shared normalization;
unlisted suffixes do not inherit this capacity. `gpt-6.1-terra` remains at the
conservative **128,000 / Known=false** fallback (107,008 before system/tools).
Concrete provider/target window overrides still take precedence.

Authoritative capacity research is **pending after agent restart**; no research
or restart was performed for this provisional update. Earlier research recorded
HTTP 403 from official model pages under both
`https://platform.openai.com/docs/models/<id>` and
`https://developers.openai.com/api/docs/models/<id>` on 2026-11-30. The
[OpenAI release notes](https://help.openai.com/en/articles/9624314-model-release-notes)
confirmed the exact IDs and rollout/API features but did not state context/output
limits; the Codex models page also returned HTTP 403. This earlier evidence does
not verify the inherited capacity. No authenticated inventory or live inference
verification was performed; provider/account/subscription limits remain a gap.

### Validation for this change

Before implementation, the amended `TestRefreshed` lookup and agent-budget
regressions failed: Sol/Astra returned 128,000 / unknown and 107,008 available
input instead of the approved 1,050,000 / known and 936,808. After implementation,
the full contextmeter, modelwindow and requestassembly suites pass, including
provider-window override checks. Targeted agent budget tests also pass
(`TestRefreshed`, `TestEstimateRequestBudget`, `TestTrimMessagesToBudget`).

Earlier validation of the Claude refresh recorded passing config and
modelevidence suites, but a full agent-suite failure in
`TestToolLoop_SmallWindowKeepsGrantedToolsAdvertised`: 14,821 request tokens
versus a 14,745 safe budget (16,384 context, 4,096 output reserve). That earlier
check also failed with its baseline tokenizer restored. The full agent suite
was not rerun for this bounded provisional update; no unrelated tool-budget
policy was changed.

## Anthropic shipped output cap (2026-12-22)

The [Anthropic models overview](https://platform.claude.com/docs/en/models/overview)
was fetched on 2026-12-22. Its "All models" table documents a **128K-token
maximum output** for every current Claude ID that
`modelevidence.temperatureUnsupportedClaude` names, each with its own model
page: `claude-fable-5-2`, `-5-1`, `-5`; `claude-mythos-5-2`, `-5-1`, `-5`;
`claude-opus-5-5`, `-5`, `-4-8`, `-4-7`; `claude-sonnet-5-5`, `-5`;
`claude-haiku-5-5`. **`claude-mythos-preview` is the gap**: deprecated
June 9, 2026 per the model-deprecations page, no model overview page, output
limit not confirmable from documentation.

`modelevidence.ShippedMaxOutputTokens` ships a fixed, deliberately
conservative **32,000** for Claude-named models on the native Anthropic API
endpoint (anthropic.com host, or the provider-name fallback the subscription
route uses). It is a vendor value, not a per-model capacity claim and not a
live model-list lookup; `claude-mythos-preview` rides it unverified.
Third-party gateways serving Claude-named models stay unknown, and every
other vendor keeps the fail-closed behavior: 8192 on the first request, no
length-stop retry. The one later exception is the pair of exact DeepInfra IDs
in "DeepInfra GLM shipped output cap" below. The host-to-worker model metadata
snapshot does not carry
the field (the Temperature precedent); the worker recomputes it from the
compiled-in table at unmarshal.

Consumers: `profilechain.routeProvider` reports the evidence as
`llm.ServingRoute.MaxOutputTokens(Known)`; the tool loop budgets each request
at the route's supported cap in place of the 8192 default (an explicit
`MaxTokensPerTurn` still wins outright, the ContextWindow/4 clamp still
bounds small windows, and a failover leg is budgeted against its own route's
metadata); `lengthStopRetryCap`'s single empty-reply retry can now run.

Budget effect (output reserve, step 6 above): at a 200,000 window with 0.9
safety, prompt space before trimming drops from 171,808 to 148,000 tokens
(−23,808); at the 1,000,000 windows of the exact Claude entries, 891,808 to
868,000 (−2.7%). The loop compactor's summary budget derives from the
context window alone and is unchanged. No live inference verified these
entries.

## DeepInfra GLM shipped output cap (2026-12-22)

`modelevidence.ShippedMaxOutputTokens` ships **32,768** for two exact model
IDs on the DeepInfra endpoint (`deepinfra.com` host): `zai-org/GLM-5.3` and
`zai-org/GLM-5.3-Flash`. The same IDs on any other endpoint stay unknown, and
so does every other DeepInfra model.

**Why.** These models think before they answer, and thinking counts against
the output limit. Cercano also asks them for high thinking effort
(`internal/llm/openai/reasoning_family.go`). At the 8,192 default, the local
dispatch records for December 2026 show:

| Model | Sub-agent tasks | Stopped at the limit |
|---|---|---|
| `zai-org/GLM-5.3-Flash` | 300 | 38 (12.7%) |
| `zai-org/GLM-5.3` | 63 | 17 (27.0%) |

"Stopped at the limit" counts tasks that had a reply with a length stop and
no tool call. In 49 of those 55 tasks (32 and 17) the reply was thinking only:
the model wrote no answer. Those 49 tasks hold 50 such replies, and in 48 of
the 50 the provider reported the full limit as thinking.

**Published limit.** `https://api.deepinfra.com/models/<id>` was fetched on
2026-12-22. It reports `max_output_tokens` 131,072 for `zai-org/GLM-5.3` and
1,048,576 for `zai-org/GLM-5.3-Flash`. The shipped 32,768 is deliberately far
below both. It is not a capacity claim.

**Live evidence.** Five recorded requests that had stopped at the limit were
sent again on 2026-12-22 with `max_tokens` 32,768, and one of them also with
8,192:

| Recorded request | Model | Limit | Thinking tokens | Result |
|---|---|---|---|---|
| `aa7a6aa9`, step 14 | GLM-5.3-Flash | 8,192 | 8,192 | Cut off, no answer, no tool call |
| `aa7a6aa9`, step 14 | GLM-5.3-Flash | 32,768 | 12,652 | 2 tool calls |
| `2bc8a1f9`, step 7 | GLM-5.3-Flash | 32,768 | 8,882 | 3 tool calls |
| `25a28077`, step 7 | GLM-5.3 | 32,768 | 3,605 | 2 tool calls |
| `6125046b`, step 10 | GLM-5.3-Flash | 32,768 | 611 | 2 tool calls |
| `b692951c`, step 11 | GLM-5.3 | 32,768 | 33 | 2 tool calls |

Limits of this evidence: each request ran once. They are not exact replays,
because the diagnostic tool accepts text-only history, so earlier tool calls
were a text transcript and earlier thinking was removed. Three of the five
used fewer than 8,192 thinking tokens this time, so only two of them show
that the larger limit was necessary. No value between 8,192 and 32,768 and no
value above 32,768 was tested. A lower thinking effort was not tested.

**Budget effect** (output reserve, step 6 above): at the 1,048,576 window
that DeepInfra publishes for both IDs, with 0.9 safety, prompt space before
trimming drops from 935,526 to 910,950 tokens (−24,576, −2.6%). The
`ContextWindow/4` clamp is 262,144 and does not apply. An explicit
`MaxTokensPerTurn` still wins.

**Thinking-only replies are no longer shown as answers.** For a GLM-family
model on a cloud endpoint, a reply that stops at the output limit with only
`reasoning_content` now has no visible text (`thinkingOnlyCutOff` in
`internal/llm/openai/client.go`). Before, the thinking was shown as the reply.
The tool loop then sent a second request that asked the model to continue its
own thinking with tools disabled. That second request ran three times on GLM,
all on 2026-12-22: one failed, one was flagged as a no-op, and one was
reported as completed with thinking in its result. Now the tool loop reports
`output_truncated` after one request, and the message names the thinking
token count when the provider reports it. Other models and local llama-server
GLM keep the recovery of an answer from `reasoning_content`.

## ChatGPT Premium: GPT-6.3 Astra (2026-12-18)

`gpt-6.3-astra` is the shipped Premium default for ChatGPT subscription
profiles. Economy (`gpt-6.1-terra`), Standard (`gpt-6.2-sol`), API-key defaults,
and explicit choices are unchanged. The setup wizard and generated enterprise
catalog recommend Astra for the subscription route only. If it is absent from
the authenticated catalog, the CLI chat-model picker offers it as a selectable
shipped recommendation with access unconfirmed. A live row takes precedence,
including its restrictions. Discovery itself still returns only account
inventory, and the image picker does not gain an unconfirmed Astra row.

[OpenAI's pinned Codex model registry](https://github.com/openai/codex/blob/a4b1d1879f9bb9f082e6930a55fdacea9a747cca/codex-rs/models-manager/models.json)
was checked on 2026-12-18. It lists image input for the exact slug, which supports
shipped vision routing on ChatGPT—not entitlement or confirmation that the
model will serve a given account. The registry lists Codex context settings of
272,000 and 872,000 tokens; the [public API model page](https://developers.openai.com/api/docs/models/gpt-6.3-astra)
reports 1,050,000 total context, 922,000 maximum input, and 128,000 maximum output
for the public API. Neither is used as a confirmed serving limit for this
subscription route. No subscription output or temperature policy was added.
Cercano uses 1,050,000 tokens as the local context window for `gpt-6.3-astra`
when the provider or target supplies no capacity. As with Astra 6.2, 90% safety
and an 8,192-token output reserve leave 936,808 tokens before system and tool
costs. This estimate exceeds the public API input limit by 14,808 tokens and
is not a verified subscription limit.
