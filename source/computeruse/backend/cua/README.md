# Bounded macOS window-state decoding

`DecodeWindowState` is a pure decoder for the **CallToolResult value itself**,
not JSON-RPC or CLI envelopes. It corresponds to `WindowObservationRequest`:
PNG, markdown, full snapshot (no `since`), no output file. It calls no driver,
native API, transport, action or authorization code.

Callers must provide all positive `ResultLimits`; there are no production
quotas/defaults. Input length is checked before JSON parsing. All JSON keys
(including ignored additive fields) must be unique; one JSON value is required.
Envelope keys are closed, structured metadata is additive and allowlisted for
retention. Content blocks are capped before parsing the next block. Temporary
JSON token storage is proportional to the input byte cap; nesting is additionally
limited to 64. Integer metadata uses integer JSON unmarshalling, never float
conversion. Exact target equality is mandatory for returned observations.

Base64 is strict padded standard encoding without newlines. Decoded allocation
is bounded first; `png.DecodeConfig` validates **only the PNG header/config**, not
the entire image, compressed payload, trailing bytes, or renderability. Width,
height, overflow-safe area and the request's long-edge limit are checked without
allocating pixel buffers. A later renderer must independently validate/bound full
decoding. This package deliberately does not render.

`ResultRefused` (upstream `isError:true`) has text but no observation/image/capture.
Malformed and limit failures return static errors and no result data. Partial
observations retain sensitive text/tree and optional header-validated PNG bytes.
`ScreenshotAvailable` is false without matching nonzero reported dimensions,
positive macOS scale, `screenshot_frame_valid:true`, and a nonblank capture ID.
Missing screenshot, failed frame, or missing capture is not success. AX-only is
supported. Tree availability requires a tree field and snapshot ID, not a proof
of completeness. Degraded/truncated/incomplete requested trees remain partial.
In particular the pinned macOS producer reports `elements_complete:false`, so a
normal AX-containing result remains conservatively partial here.

Even `ResultObservation` and availability booleans describe structure only:
**no actionability, effect, freshness, ownership, permission, or authorization
is established**. No coordinate frame is invented, and nothing is converted to
`capture.Metadata`. `screenshot_scale` is retained as the macOS producer's raw
backing scale, not a portable delivered-image coordinate transform. Returned
sensitive structs redact all `fmt` formatting, including `%+v` and `%#v`; direct
field access/serialization remains sensitive and must not be logged.

## Source provenance (verified public pinned source, not live evidence)

Pinned commit: `80687f6acf4be10997f1d80cd7db1cb974775d9d`.
Exact source URLs inspected for this decoder:

- https://raw.githubusercontent.com/trycua/cua/80687f6acf4be10997f1d80cd7db1cb974775d9d/libs/cua-driver/rust/crates/cua-driver-core/src/protocol.rs
  - `Content` uses lowercase tagged text/image variants: text contains `text`;
    image contains base64 `data` and serde-renamed `mimeType` (lines 254–271).
    `image_png` sets `image/png` (282–288).
  - `ToolResult` has `content`, optional renamed `isError` and
    `structuredContent` (299–306); `error` sets `is_error: Some(true)` (322–327).
    The internal action record is skipped, not a wire field (307–311).
- https://raw.githubusercontent.com/trycua/cua/80687f6acf4be10997f1d80cd7db1cb974775d9d/libs/cua-driver/rust/crates/platform-macos/src/tools/get_window_state.rs
  - Structured payload includes `window_id`, `pid`, `elements_complete`,
    `tree_markdown` (723–731). Lines 717–721 explicitly explain why
    `let elements_complete = false` remains conservative.
  - Walk fields are applied at 740–741. `snapshot_id` is a formatted string
    and optional (750–758); `capture_id` is optional (771–773).
  - Degradation branches set `degraded:true` (815–869).
  - Delivered screenshot dimensions are `screenshot_width`/`screenshot_height`
    (910–912); `screenshot_mime_type` mirrors the encoding (919).
    Captured bounds/raw backing scale supply `screenshot_scale` and
    `screenshot_frame_valid:true` (921–929); frame errors set false (931–934).
    The capture tuple comment explicitly distinguishes delivered/native
    dimensions and raw backing scale (near 450–460); projected element frames
    instead use delivered width divided by bounds width (704–712).
  - Final result has `is_error: None` and structured content (990–995).
    Window-not-found and owner mismatch are error results (1060–1095).
- https://raw.githubusercontent.com/trycua/cua/80687f6acf4be10997f1d80cd7db1cb974775d9d/libs/cua-driver/rust/crates/cua-driver-core/src/walk_budget.rs
  - `WalkOutcome::apply` sets `structured["truncated"] = json!(self.truncated())`
    (207–213), explaining the macOS helper-produced flag.

Tests generate a tiny PNG and synthesize source-shaped envelopes. They are
**synthetic source-grounded tests, not captured live evidence**. No source
fetch is needed to run them. Offline verification from `source/computeruse`:

```
GOPROXY=off GOSUMDB=off go test -race ./backend/cua
GOPROXY=off GOSUMDB=off go vet ./backend/cua
```

## Pure window-pixel single-left-click construction

`WindowPixelClickRequest` and the private `buildWindowPixelClickRequest` construct
**only** a pinned macOS `click` argument subset: positive explicit pid/window,
nonblank session/capture ID, finite in-image screenshot-pixel x/y, explicit
`background` or `foreground`, `scope:"window"`, `count:1`, `button:"left"`.
Caller-supplied positive image dimensions are local bounds only; upper edges are
exclusive. Coordinates are forwarded unchanged, without scale/frame conversion.
No modifiers, AX token/action, zoom, debug output, desktop scope or reserved
transport context can be supplied through this builder. There is no click
execution API, automatic escalation, retry or dispatch. `ExecuteWindowObservation`
and the mcpstdio allowlist remain observation-only.

This is intentionally **construction shape, not driver admission**. Nonblank
capture IDs are opaque, not checked against the driver's capture-ID grammar.
The pinned driver separately resolves trusted session binding, parses the ID,
checks registry/session generation, expiry, exact target and live dimensions,
maps screenshot coordinates, and atomically consumes an admitted capture.
None of those operations or policies is reimplemented here. Matching caller
labels/dimensions establish no authority. Trusted composition must establish
exact target/capture provenance and session continuity, authorization/grants,
live-target validity/actionability and any foreground approval before a future
execution boundary. Explicit background is the driver's strict no-escalation
mode; foreground is only a request choice, not evidence of approval. No new
permission or age policy is introduced. Generic `capture.Metadata` is not used:
its required FrameID and Scale do not match this wire contract.

Pinned ToolDef and relevant parser/admission excerpts with exact URLs and source
line ranges are retained in `testdata/click.source-excerpts.md`. The schema fixture
is a documented projection, not an installed-driver describe result or live
capture. Tests are offline synthetic construction checks only. Sensitive request
values and nonnil pointers redact all fmt verbs; extracted fields and JSON remain
sensitive and must not be logged.
