# Delegation budgets

Agentic delegation uses its own saved `delegation` configuration, not the
foreground `tool_loop` settings. Resolution is per field, in descending priority:
trusted internal spec override, saved class override, saved global override,
built-in default. Public model-authored dispatch arguments do not accept numeric
budget overrides. Budgets neither grant tools nor change approvals or routing.

Investigation and implementation default to **500 rounds / 25,000,000 cumulative
tokens**, regardless of quality. Every other class (including reconnaissance)
defaults to **200 rounds**, with **1,000,000 tokens for Economy** and
**10,000,000 for other qualities**. Zero inherits the next lower layer; positive
values cap that dimension; `-1` explicitly removes that dimension's cap. Values
below `-1` and resolved combinations disabling both caps are rejected.

Example top-level configuration (omitting this entire section uses defaults):

```yaml
delegation:
  global:
    max_iterations: 200
    token_budget: 10000000
  classes:
    investigation:
      max_iterations: 500
      token_budget: 25000000
    implementation:
      max_iterations: 500
      token_budget: 25000000
    reconnaissance:
      max_iterations: 0       # inherits global 200
      token_budget: 1000000
```

Example disabling rounds only, retaining class-specific token caps:

```yaml
delegation:
  global:
    max_iterations: -1
    token_budget: 0           # inherits each class's built-in token cap
```

A global value overrides built-ins for *all* classes, including investigation
and implementation; it is not merely a fallback for unnamed classes.

## Units and stopping

A round is a tool-enabled model turn, not an individual tool call: one round can
emit multiple calls. At the round cap, the loop can make one final **no-tools**
model request to summarize completed work. That successful summary still carries
`iteration_exhaustion`, not ordinary completion.

The cumulative token cap counts provider-reported input plus output across model
requests, including repeated context. It is distinct from per-response output
limits (`MaxTokens`), context-window size, tool-call count, elapsed time and
currency cost. Enforcement is retrospective: a response may cross the cap before
its reported usage is available. Pending tool calls are not executed after that
crossing; a usable no-tools final answer is retained. The final cap-summary
request can also add usage. This is not a hard billing ceiling. Increasing limits
can materially increase cloud charges and local resource consumption; route and
quality still determine actual pricing.

Results distinguish `completed`, `iteration_exhaustion`,
`cumulative_token_exhaustion`, `cancellation`, and `execution_failure`. Completed
work and partial handoff evidence are retained when available. Inspect termination
and errors as well as text; a summary is not proof the requested work finished.
Task lifecycle completion is distinct from budget completion.

Background tasks outlive the launching turn and cancellation of a waiter;
`task_stop` explicitly cancels execution. There is no wall-clock cap, stall
detection, or automatic budget extension in this policy.
