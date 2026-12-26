# Qwen4-35B-A3B: Q4_K_M vs Q8_K_XL tool-calling battery (2026-12-23)

## Question

Does the curated-catalog default (Unsloth dynamic UD-Q4_K_M, 32.8 GiB) lose
agentic tool-calling quality versus the near-lossless UD-Q8_K_XL (58.0 GiB)
on the same hardware and binary? The published literature (llama.cpp KLD
tables, arXiv:2601.14277, arXiv:2505.20276) says Q4-vs-Q8 deltas are small
on static benchmarks and grow on long/agentic inputs, but contains no
direct Q4-vs-Q8 agentic tool-use comparison for this model.

## Setup

- Binary: same local build for both quants, llama.cpp master `d3b8b1d7`
  (AppleClang 21, darwin-arm64), which supports `qwen4exp`.
- Servers: Q4 on 127.0.0.1:8097 (ctx 262144), Q8 on 127.0.0.1:8098
  (ctx 131072), both `--no-mmproj`, `reasoning_effort=high`, alias
  `qwen4-35b-a3b-q4` / `qwen4-35b-a3b-q8`.
- Battery: `scratch/q4_q8_battery.py` (this directory), 22 tasks, canned
  tool responses, greedy decoding (`temperature=0`), identical prompts and
  tool schemas, max 6 tool rounds, programmatic scoring of tool names,
  argument subsets, parallel-call counts, and final answers.
- Tasks cover: exact argument fidelity (units, signed floats, paths with
  spaces, nested JSON with escaped quotes, enum selection), multi-step
  tool chains (search -> read, search -> calculate), tool restraint
  (do-not-use-tools), parallel tool calls, a reasoning trap
  (bat-and-ball), and two long-context needle tasks (~8K and ~32K
  token haystacks).
- Host: Apple Silicon, 128 GiB RAM. Both servers ran concurrently; each
  model's battery ran sequentially against its own server.

## Results

| Metric | Q4_K_M (UD) | Q8_K_XL (UD) |
|---|---|---|
| Tasks passed | **22 / 22** | **22 / 22** |
| Total wall time | 53.1 s | 64.8 s |
| Completion tokens | 2,329 | 2,396 |
| Median per-task latency | ~1.2 s | ~2.0 s |

Per-task detail: `battery-q4.json`, `battery-q8.json`.

- **Zero divergence on tool-call correctness.** Every argument-fidelity,
  multi-step, parallel-call, restraint, and enum check passed on both
  quants, including the escaped-quote JSON payload and the
  path-with-space cases.
- **Both long-context needles passed** (8K and 32K haystacks, secret at
  50% / 80% depth) on both quants. Note: 32K-prompt eval was served from
  the prompt cache on the final run (~2 s both); the first-pass cold runs
  were ~64 s (Q4) and ~65 s (Q8) — cold prompt eval is not a differentiator.
- **Q4 was ~20% faster end-to-end** at short completions, matching the
  earlier standalone speed measurement (~83 vs ~65 tok/s).
- **Behavioral style differed slightly, not correctness**: on
  bat-and-ball, Q4 solved it inline; Q8 called the calculator with the
  correct expression `(1.10 - 1.00) / 2` then answered $0.05. Both are
  valid agentic behavior; only the answer was scored.

## Harness note

The first run scored Q8 as failing `bat_and_ball` — a harness bug: the
task expected no tool calls with a 1-round budget, but Q8's calculator
use was legitimate. The task was fixed to score the answer only, and the
full battery was re-run for both quants with the fixed script. The
committed JSONs are from that consistent final run.

## Conclusion

On this model, hardware, and binary, the dynamic Q4_K_M default shows
**no measurable tool-calling quality loss versus Q8_K_XL** across 22
agentic-style probes, while being 20% faster and 43% smaller. This is
consistent with (and strengthens) the cross-model literature finding that
UD-4bit quants recover most of the Q4-to-Q8 gap; the theoretical residual
concern (KL-divergence churn compounding in long agent loops) did not
surface at this battery's scale. Revisit with a longer-horizon battery
(50+ step rollouts) only if field reports suggest degradation.

## Long-context verification (added same day)

Follow-up question: can a single conversation actually use the model's
full 1,048,576-token window? llama-server's unified KV pool means
`--ctx-size N` is a *shared* pool — the earlier 262144 profile capped one
conversation at 256K (memory confirmed it: 28.9 GB vs 23.9 GB RSS between
256K and 32K pools, i.e. ~23 KB/position, not 4×262K per-slot).

Verified live on the Q4 quant (llama.cpp `d3b8b1d7`):

- `--ctx-size 1048576` loads in ~6 s, `n_ctx_slot = 1048576`, no
  training-context capping (1,048,576 is the model's native window).
- RSS 50 GB with the 1M pool allocated; 48.5 GB after the probe below.
- Needle test: a **544,165-token** prompt (~17K-line maintenance log,
  secret at 75% depth ≈ 408K tokens in) answered correctly in 572 s
  (~995 tok/s prompt eval). This is >2× the old 262K per-conversation cap.

Catalog profiles updated accordingly: 48 GB → 262144 (measured 28.9 GB
RSS fits), 96 GB and 128 GB → 1048576 (~50 GB RSS fits both tiers).

## Artifacts

- `q4_q8_battery.py` — the battery script (frozen copy of
  `scratch/q4_q8_battery.py` as of the final run).
- `battery-q4.json`, `battery-q8.json` — per-task results from the final
  consistent run.
