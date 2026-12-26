# Non-sensitive driver metadata fixtures

Captured on 2026-11-27, macOS darwin/arm64, from the installed executable
`/Users/bryancostanich/.local/bin/cua-driver`, required version **0.59.1**.

- `cua-driver.version.txt`: exact stdout of `cua-driver --version`.
- `get_window_state.describe.txt`: exact stdout of `cua-driver describe get_window_state`.

Both commands exited 0 with empty stderr. Initial metadata queries used
RunCommand with a 15-second timeout. They were repeated with stdout redirected
verbatim to these files, also with a 15-second timeout. Every invocation set:

```
DO_NOT_TRACK=1
CUA_DRIVER_RS_TELEMETRY_ENABLED=false
CUA_DRIVER_RS_UPDATE_CHECK=false
```

Only version/describe metadata commands were invoked. No call, serve, MCP,
native observation, desktop action, or response capture was performed. These
files contain public tool descriptions and JSON input schema, not screen data,
accessibility content, credentials, request results or a response schema.

The source input schema supports request construction tests only. It does not
prove runtime behavior, response shape, authentication, permission enforcement,
telemetry suppression in other launch paths, or platform acceptance. Tests read
these fixtures offline and never invoke the driver.

## Pinned source-only click construction fixtures

Added from public source at commit
`80687f6acf4be10997f1d80cd7db1cb974775d9d` (the existing 0.59.1 mapping),
not by invoking the installed driver:

- `click.source-excerpts.md`: bounded verbatim macOS click ToolDef, relevant
  parser/session/delivery and capture-admission excerpts, each with exact pinned
  URL and original line ranges. MIT source attribution retained. These show
  upstream runtime admission; the pure builder does not perform that admission.
- `click.schema-subset.json`: JSON projection of that ToolDef's input schema,
  removing comments and expanding `session_schema()` to its exact `type:string`
  constraint (documentation description omitted). The unused `element_token`
  fragment is omitted rather than expanded; all other property constraints,
  enums, required list and additionalProperties are retained. This is not the
  full upstream schema and does not add fields or policies. Descriptions copied
  from source do not grant implementation scope.

Only exact pinned public source and needed references were fetched. No native
calls, desktop observations/actions, stores, retained directories or dependency
downloads were used to produce these fixtures. No fetch is required by tests.

## Shared ActionResult contract (source-only, not a click response fixture)

The action-report decoder and synthetic inline tests use only this fetched source:
https://raw.githubusercontent.com/trycua/cua/80687f6acf4be10997f1d80cd7db1cb974775d9d/libs/cua-driver/rust/crates/cua-driver-contract/src/outputs.rs

Source attribution: SPDX-License-Identifier: MIT; Copyright (c) 2026 Cua AI, Inc.
Bounded provenance excerpts/locations from that exact pinned file:

- Lines 584–717 define ActionEffect, ActionRoute, ActionDeliveryMode,
  ActionDelivery, ActionEvidenceKind, ActionEvidence, ActionError,
  ActionEscalationTarget/Reason, ActionEscalation, and ActionResult.
  Closed records use `#[serde(deny_unknown_fields)]`.
  `pub delivered_count: Option<u32>` preserves zero; evidence kinds are
  `ValueReadback` and `WindowChange` with snake_case serialization.
  Diagnostic string fields are optional except `ActionError.code`.
- Lines 719–730 define the closed ActionNextCall with `pub tool: String`
  and `pub arguments: String` using `#[serde(with = "json_object_text")]`.
  The adapter immediately below requires a JSON object on the wire, while SDK
  records carry JSON text. ActionResult.fast_path likewise has a documented
  object schema; its optional adapter maps other JSON values to None. The local
  decoder intentionally requires object/null rather than silently dropping a
  non-object value.
- Lines 808–838 implement `validate_invariants`: confirmed requires a nonempty
  evidence list; partial requires delivered_count; refused forbids any Some
  delivery/evidence (including empty evidence); nonrefused forbids Some error.
  These invariants do not require positive counts or error presence on refusal.

This is a structured-record contract only. No complete producer-chain conclusion
was reached; no assertion is made that every click emits this structured shape,
or that an internal action_result field is serialized. Generic MCP/tool failure
shapes are not this contract and must not become action success. No source fetch
is needed by tests, and no additional producer-chain research, native calls,
stores, desktop actions or live response capture was performed for this decoder.
