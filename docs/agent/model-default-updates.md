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
4. **Check vision independently.** Review
   `source/server/internal/modelevidence/shipped.go` and metadata tests. Image input,
   tools, reasoning and output modalities do not establish a context capacity.
5. **Verify context AND output limits.** Use authoritative model/endpoint docs for
   the exact ID, not family resemblance, a pricing table, or a model-generated
   answer. Record total context, maximum output, units and any beta headers,
   tier/endpoint restrictions. Update narrow entries in
   `source/server/internal/contextmeter/tokenizer.go` only with evidence. Do not
   copy the legacy GPT capacity to successors without verification; preserve
   conservative unknown-ID behavior when evidence is unavailable.
6. **Check effective budget, not just the lookup.** Follow `ModelWindowFor` through
   `internal/modelwindow`, `internal/requestassembly`, and
   `internal/agent/budget.go`. Provider/concrete target windows take precedence;
   managed `llama_server` config is not serving-capacity evidence. A published
   window is not all available input: request accounting includes system, tools,
   messages and output reserve within a safety fraction (default 90%). With the
   normal 8,192 output reserve, a 128,000 fallback leaves 107,008 tokens before
   system/tools, not the 936,808 available for the legacy 1,050,000 window.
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

The refreshed GPT IDs `gpt-6.1-terra`, `gpt-6.2-sol`, and `gpt-6.2-astra` still
return **128,000 with `Known=false`**. This is a conservative fallback, **not a
verified provider capacity**. Fetches of their official model pages under both
`https://platform.openai.com/docs/models/<id>` and
`https://developers.openai.com/api/docs/models/<id>` returned HTTP 403 on
2026-11-30. The [OpenAI release notes](https://help.openai.com/en/articles/9624314-model-release-notes)
confirm the exact IDs, Terra's API/subscription rollout (October 26) and Sol/Astra's
API image input and Responses/Chat Completions support (November 17), but do not
state context/output limits. The Codex models page also returned HTTP 403.
Do not transfer the legacy 1,050,000 figure from `gpt-6-astra`/`gpt-6.1-sol`:
existing tests label that figure user-supplied, not independently verified.
The GPT capacity fix remains blocked pending accessible authoritative limits;
regressions pin the current fallback and its 107,008-token input budget rather
than inventing a larger capacity. No authenticated inventory or live inference
verification was performed; provider/account/subscription limits remain a gap.

### Validation for this change

The contextmeter, modelwindow, requestassembly, config and modelevidence package
suites pass, as does `go test ./internal/agent -run TestRefreshedDefaultInputBudgets
-count=1 -v`. The full agent package suite is not green:
`TestToolLoop_SmallWindowKeepsGrantedToolsAdvertised` fails with 14,821 request
tokens versus a 14,745 safe budget (16,384 context, 4,096 output reserve).
The same focused test fails with the HEAD/baseline tokenizer restored temporarily,
so it is not caused by the exact capacity entries; no unrelated tool-budget policy
was changed to make the suite pass.
