# Internal bounded Cua observation bridge

`New(exchange, resolver, Config)` implements `broker.Backend`; compose that backend
with the existing broker and generated-interface `internal/service` adapter.
No production composition or transport is provided. Tests invoke the generated
server interface directly with real broker/payload store and a fake exchange.

The bridge also implements the optional `broker.ObservationBackend`. The broker
selects that method instead of `Backend.Observe` when available; existing
byte-only backends need no changes and dispatch still makes one backend call.

## Trust and limits

- `TargetResolver` maps an opaque target token to a fully explicit validated
  `cua.WindowObservationRequest`. Tokens are neither Cua syntax nor authority.
  This resolver is **not authentication**; service attachment resolution and
  broker authorization remain separate trusted composition responsibilities.
- Every positive `ResultLimits` field and `MaxEnvelopeBytes` is mandatory; no
  driver defaults or production quotas are invented. Invalid configuration is
  rejected before calls; invalid resolved requests never reach the exchange.
- `ExecuteWindowObservation` uses the existing private builder and decoder.
  Exactly one `get_window_state` call: no arbitrary method, retry, fallback,
  output file, driver invocation, native API, process, listener, or network.
- The injected trusted `Exchange` MUST bound response bytes **while reading**,
  honor context, transfer exclusive ownership of response bytes even on error,
  and neither retain nor log sensitive arguments/results/errors. A post-read
  length check is defense in depth, not protection against an unbounded reader.
- Decoder caps apply to input JSON, blocks, PNG bytes, dimensions and area.
  Normalized JSON has a separate post-encoding cap, checked before publication.
  Encoding may temporarily allocate more than the envelope cap; input limits
  bound that allocation, including escaping/base64 expansion. Broker payload
  limits must independently accommodate (or reject) the envelope.

## Sensitive internal envelope

`cercano.internal.window-observation.v1` is Cercano-owned internal JSON, not a
shared consumer/protobuf contract. It retains only selected observation fields:
partial/available distinction, capture/snapshot IDs, dimensions, producer scale,
optional producer-frame/completeness/degradation flags, tree and base64 PNG.
Upstream root, free text, tool request syntax and target selectors are excluded.
Unknown additive metadata is discarded. Refusals/errors produce a static error
and no payload; raw errors are never returned or logged. Status has no sensitive
metadata; all selected fields travel inside broker-stored envelope bytes.

Coordinate semantics are explicitly unknown. Producer scale/frame-valid are raw
claims, not a coordinate conversion or portable frame. Actionability, freshness,
authorization, ownership and native effects are not established. PNG validation
is header-only; full decoding/renderability remains unverified. Partial success
is still an observation, not evidence of complete requested modalities.

Owned raw response and temporary PNG buffers are cleared where safe, including
error paths. The broker owns successful envelope bytes and clears its transient
copy after storing. Fetch returns separate bytes whose retention belongs to the
caller. This is best-effort disposal, **not secure erasure**: immutable strings,
JSON internals, allocator copies and caller/transport copies are not zeroized.

## Typed screenshot candidate (neutral evidence only)

The bridge projects an optional broker-owned candidate directly from the
successfully decoded observation and exact resolved request, never from the
normalized JSON. It contains the decoded capture ID, resolved request session
label and process/window selectors, and decoded image width/height. Projection
requires the screenshot modality and the decoder's `ScreenshotAvailable` check;
partial accessibility data does not disqualify an otherwise valid screenshot.
A tree alone, missing or structurally unavailable screenshot, refused/invalid
response, oversized envelope, or detected cancellation produces no candidate.

The two labels are sensitive, copied verbatim, nonblank valid UTF-8, and bounded
independently to 1,024 bytes each. Selectors and dimensions must be positive;
image dimensions also remain subject to the decoder limits. Projection bounds
omit the candidate rather than change the observation outcome or envelope. The
candidate carries no pixels, coordinate frame, producer scale, deadline or
permission. Its formatting and the typed result's formatting are redacted.

Only the envelope enters the payload store. After successful publication the
broker may register the candidate for the dispatching attachment, subject to
the existing registry bounds and a deadline 20 seconds from broker request
start. Late results cannot create a capture, and registration rejection does
not change the envelope or observation status. The bridge grants no authority;
current target, actionability and click authorization are not established.

## Offline verification

From repository root, reuse existing fixture module cache and local Go tooling:

```sh
python3 -B - <<'PY'
import sys
sys.path.insert(0, 'source/computeruse/scripts')
import common
packages = ['./backend/cua', './internal/cuabridge', './internal/broker', './internal/service']
common.run([common.GO, 'test', '-mod=readonly', '-buildvcs=false', '-race', '-count=1', '-skip', '^Test(DotNet|Coexistence)', *packages])
common.run([common.GO, 'vet', '-mod=readonly', '-buildvcs=false', *packages])
PY
```

`common` sets GOPROXY/GOSUMDB off, GOTOOLCHAIN local and the existing fixture
module cache. This focused run skips the .NET interop and coexistence process
fixtures. Tests cover exact allowlisted arguments, invalid bounds/config,
target mismatch, response/image/envelope oversize, partial/available/refused
results, cancellation, redaction, raw-buffer disposal, and no retries. Direct
service integration covers one exchange, Fetch, ACK, duplicate suppression and
detach before a late fake result (no publication). No live evidence is claimed.
