# Truncated loop summaries and runaway repetition in sub-agent replies

Two separate faults found on 2026-12-22 while a DeepSeek sub-agent failure was
investigated. Counts come from `~/.config/cercano/conversations.db` on that
date.

## Fault 1: a summary cut off at the output limit was accepted

The loop summarizer asked for at most 1,024 output tokens
(`compaction.DefaultSummaryOutputReserve`) and did not look at the stop reason.
`compaction.ParseSummary` is lenient, so a summary that stopped in the middle
was parsed and replaced the history it summarized.

| Summary model | Summaries with reported usage | Stopped at exactly 1,024 tokens |
|---|---|---|
| `openai/gpt-oss-120b` | 8,833 | 7,851 (88.9%) |
| `deepseek-ai/DeepSeek-V4-Flash-0731` | 8,291 | 7,373 (88.9%) |
| `claude-haiku-5-5` | 467 | 465 (99.6%) |
| local `glm-4.5-air` | 40 | 26 (65.0%) |

The `gpt-6` models on the ChatGPT subscription route are not in this table.
That route does not send an output limit (`responses/client.go`), so their
summaries were not cut off. They show the size a summary has with no limit:
`gpt-6.1-terra` went above 1,024 tokens in 8,408 of 39,209 summaries (largest
3,150) and `gpt-6-luna` in 9,423 of 22,562 (largest 9,378).

The prompt asked for `OPEN` and `STATE` last, so those were the sections a
cut-off summary lost. Of the DeepSeek summaries that stopped at the limit,
98.6% had no `STATE` section.

### Fix

- `agent.Response.StopReason` carries the provider stop reason out of
  `InferenceTurnRunner`.
- `loopcompact.BuildSummarizer` rejects a summary whose stop reason is a length
  stop, before it is parsed. Usage is still recorded. The pass fails with
  reason `summary_truncated` and the history stays as it was.
- Cloud summaries get 4,096 output tokens (`cloudSummaryAllowance`). Local
  summaries keep the 1,024-token reserve, because local chunk packing is sized
  from the context window with that reserve.
- The prompt asks for `GOAL`, `STATE` and `OPEN` first and states a target of
  less than 1,024 tokens.

### Live check

Four recorded DeepSeek summary requests that had stopped at 1,024 tokens were
sent again on 2026-12-22 through the `reasoning_diagnostic` tool at
temperature 0. This check shows that the summaries complete. It did not
measure summary quality.

| Request | Prompt | Limit | Result |
|---|---|---|---|
| `fb3a743b` | old | 1,024 | cut off at 1,024 |
| `fb3a743b` | old | 4,096 | complete, 1,967 tokens |
| `fb3a743b` | new | 4,096 | complete, 1,572 tokens |
| `abb9743d` | new | 4,096 | complete, 1,542 tokens |
| `09924db7` | new | 4,096 | complete, 1,575 tokens |
| `2b61d6df` | new | 4,096 | complete, 936 tokens |

DeepSeek did not obey the 1,024-token target in three of four requests. The
larger limit is the part of the fix that makes the summaries complete.

### Known limits

- A rejected summary is tried again on the next loop step. There is no
  back-off. Summary requests use temperature 0, so the same segment can fail
  the same way each time. Then compaction makes no progress for that task and
  each step pays for one more summary request. No cloud request did this at
  4,096 tokens in the live check.
- The local route keeps the 1,024-token limit, and 26 of 40 recorded local
  summaries stopped at it. With this change those summaries are rejected, not
  accepted with their end missing. This was not tested on a local model.
- The same summarizer serves background compaction of the main chat
  (`cmd/cercano/production_scheduling.go`), so both changes apply there too.
- Only the stop reasons `length` and `max_tokens` are treated as a cut-off.
  The OpenAI Responses route with an API key reports a cut-off in a different
  way. That route was not tested and is not covered.

## Fault 2: a reply that repeated one passage ran to the output limit

A model sometimes repeats one passage until it reaches the output limit. The
tool loop treated that reply as a normal cut-off answer and asked the model to
"continue exactly where your text stopped", which sent the repeated text back.

A scan of every stored assistant text block of 768 bytes or more (15,272
blocks) found seven such replies in six sub-agent tasks:

| Task | Model | Date | Reply size | Passage |
|---|---|---|---|---|
| `3de7e288` | local `glm-4.5-air` | 2026-09-11 | 49,670 bytes | 628 bytes |
| `5bdbf802` | local `glm-4.5-air` | 2026-09-18 | 46,997 bytes | 817 bytes |
| `e90a13ac` | `zai-org/GLM-5.3-Flash` | 2026-10-19 | 31,116 bytes | 74 bytes |
| `ebf883ef` | `zai-org/GLM-5.3-Flash` | 2026-10-19 | 36,128 bytes | 291 bytes |
| `61f4e094` | `deepseek-ai/DeepSeek-V4-Flash-0731` | 2026-12-22 | 35,508 and 35,499 bytes | 182 bytes |
| `bdd34d4b` | `deepseek-ai/DeepSeek-V4-Flash-0731` | 2026-12-22 | 33,344 bytes | 281 bytes |

In `61f4e094` the continuation request repeated the passage again and the task
failed. In `bdd34d4b` the continuation request, which has tools disabled,
returned a real answer of 11,026 characters. The task was reported as
completed, and its result text was the 33,344 bytes of repeated text followed
by that answer.

### Fix

`agent.guardedStream` (`internal/agent/repetition.go`) reads the visible text
of each reply as it streams. When the newest text is eight exact, back-to-back
copies of one sentence-like passage of 32 to 1,024 bytes, covering at least
768 bytes, it stops reading and returns the typed error
`llm.ErrOutputRepetition` (`output_repetition`). The reply is not added to
history and no continuation is requested. The error is not retried and not
failed over. A sub-agent's parent receives the partial-work notice and the
transcript pointer.

Text in code fences, indented blocks, table rows, statements and structured
data is out of scope, and so is tool-call input and reasoning.

On the stored replies the rule stops all seven loops, 1,472 to 13,156 bytes
into the reply, and matches no other block.

### Known limits

- The task fails when the loop is found. In `bdd34d4b` the old continuation
  recovered a real answer, so that task would now fail in place of returning
  the answer with the repeated text in front of it. A recovery request that
  does not send the repeated text back is not implemented.
- The rule needs exact copies. A loop that changes a word in each copy is not
  found.
- Loops with no sentence shape are not found. Three stored replies repeat a
  tool name (`Read, Read, Read, ...`) inside a summary line that Cercano
  itself writes; that is a different fault.
- The cause of the loops is not known. Temperature 0 is one possible
  contributor and was not tested.
