# Development observation protocol

This is a changeable, unstable development slice, not a stable compatibility
contract. Rebuild consumers together. The single import-free
`cercano/computeruse/development/broker.proto` retains the identity service and
adds unary Observe, GetStatus, Fetch, Acknowledge, Cancel, and GetReadiness methods. Generated
Go and C# bindings and local selfchecks define the shared wire surface.
`internal/service` now implements the Go handler adapter with direct-invocation
fake-backend tests. There is no listener, authentication implementation, native
integration, network exercise, or new dependency. Identity fingerprints remain source/build
diagnostics, not authentication or semantic compatibility.

## Wire semantics

- Observe takes a bytes operation ID and a string target; subsequent methods take
  only the operation ID. IDs must be exactly 32 bytes and not all zero. They are
  scoped by trusted attachment, not globally authoritative bearer tokens.
- Target is a sensitive, untrusted selector, never authorization. Do not put it in
  public diagnostics. Authority, attachment, and client labels are absent from
  the wire. No Attach, Change, or Detach RPC exists.
- Reusing an ID within its scope never reexecutes, even with a different target.
- OperationStatus carries ADMITTED, DISPATCHED, OBSERVED, UNKNOWN,
  NOT_DISPATCHED, or EXPIRED. UNSPECIFIED and unrecognized numeric values are
  semantically invalid, even though protobuf can decode them. OBSERVED does not
  promise payload is still available; UNKNOWN is not proof of absence.
- Fetch returns an opaque bytes envelope. All sensitive result metadata stays
  inside it for now, including any future capture details, provenance, target
  details, or diagnostics. No typed result metadata or envelope format is added.
- Acknowledge releases only an existing payload. It does not cancel work and is
  not a barrier against future publication. Cancel is advisory. Both return an
  empty receipt, not proof of cancellation or payload availability.

## Service adapter and future authenticated mapping

`internal/service` implements the generated server interface against the broker
core, using an injected trusted attachment resolver. It rejects missing identity,
invalid IDs, invalid UTF-8 and targets beyond an explicit byte cap; maps statuses
and errors explicitly; and preserves duplicate suppression and the status,
fetch, ACK, and cancellation semantics above. Direct-invocation tests exercise
client isolation, concurrent duplicates, cancellation, capacity, payload ownership
and sanitized errors without a listener.

Production composition must authenticate context and derive trusted attachment
scope there, never from target, request metadata or caller-supplied labels. The
injected resolver is a trust boundary, not implemented authentication. Attachment
lifecycle remains out of band. Native authorization, transport protection, envelope
encoding, message-size limits before deserialization, and actual cross-process
Go/.NET delivery remain unimplemented or unverified.

## Offline checks

`testdata/observation-vectors.json` contains canonical positive protobuf bytes,
all six meaningful statuses, a binary opaque envelope, empty payload/receipt,
and protobuf-decodable but semantically invalid missing/short/long/all-zero IDs
and unspecified/unknown/negative statuses. Go selfcheck and the .NET Consumer
independently construct and encode expected messages, decode and compare fields,
check semantic validity, and inspect generated unary method descriptors without
network access. These are local checks, not production validators or transport
acceptance tests; canonical examples do not impose a canonical-input policy.

From the repository root, use existing pinned, cached tooling:

```sh
python3 source/computeruse/scripts/generate.py
python3 source/computeruse/scripts/verify.py
```

Generation also refreshes `testdata/identity.json` from the source fingerprint;
do not hand-edit its digest or wire bytes. Verification checks generated drift,
Go tests/race/vet and the executable selfcheck, and the offline .NET consumer.
No compatibility machinery or additional approval gate is introduced.

## Informational readiness

`GetReadiness(ReadinessRequest)` appends an authenticated unary query with an
empty request and separate support/availability enums. Only exact `SUPPORTED`
plus `AVAILABLE` is affirmative readiness. It is **never** permission, operation
approval, a lease, a reservation, or a promise that a later Observe will succeed.
No target, client, session, operation, authorization assertion, or diagnostic is
accepted or returned. There are no attachment/create/grant wire semantics.

The handler resolves trusted identity first (the same error precedence as every
other RPC). Core checks exact active attachment membership and reads the optional
injected source under its mutex. Missing sources and source errors yield both
fields UNSPECIFIED; errors are discarded. Out-of-range enums and the contradictory
UNSUPPORTED+AVAILABLE pair normalize to both UNSPECIFIED. Partial/default values
remain nonaffirmative. Consumers must compare both exact affirmative values,
never infer readiness from nonzero or unknown future enum values.

`broker.NewWithReadiness` is trusted composition only. Its source must be bounded,
nonblocking, memory-only, and nonreentrant. It does not probe the OS or helper,
call Authority.Snapshot with a fabricated target, approve operations, dispatch,
consume operation capacity, or mutate payload/lifecycle state. All source changes
that affect authority must use existing ChangeBatch fencing for **all** affected
attachments (Change only for one). Readiness recovery never revives old tickets,
authority generations, or payloads: enforcing that rule remains a composition
obligation, not a guarantee supplied by this informational query or ChangeBatch
alone. Real readiness producers/platform probing
remain out of scope; the default source is absent/unknown.

Independent `readiness-vectors.json` canonical and semantic cases are checked by
both Go and C# consumers; the 22 observation vectors remain unchanged. The offline
Go/.NET Unix fixture also calls GetReadiness with fake trusted state; this is not
native readiness or desktop acceptance.

## Stable release gate

The development source fingerprint detects stale source definitions; it does not
establish semantic compatibility, authentication, authority, or generated-code
freshness (the generation check is separate). Rebuild broker and consumers
together during this unstable phase. Package versions are independent of the
protocol and must not be treated as a negotiated compatibility range.

Before independently released client versions coexist, establish a stable
protocol version 1, explicit supported compatibility ranges, and negotiation
and refusal tests. A matching fingerprint is not a substitute for that gate.
An incompatible client must not kill, replace or reset another client's broker.
This document defines the gate; stable version 1 has not been declared.
