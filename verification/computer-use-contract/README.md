# Independent development-contract fingerprint fixture

Advances effort plan Phase 2's deterministic contract fingerprint gate. Standard
library Go and independently implemented Python consumers share fixed JSON test
vectors. No broker schema, generated code, production authorization, native
credentials, IPC, network, desktop, retention or grant policy is introduced.
Existing transport/onboarding fixtures are not modified.

## Encoding (fixture version 1, not stable broker protocol v1)

Input is a nonempty explicit list of `(Name, Text)` source records. `Name` is a
relative ASCII path matching `[A-Za-z0-9_-]+(/[A-Za-z0-9_-]+)*\.proto`;
duplicates are rejected. `Text` is valid UTF-8. Sort records by Name's ASCII bytes.
SHA-256 the following concatenation, output lowercase hexadecimal:

1. ASCII `cercano-contract-source-v1` followed by one zero byte.
2. Unsigned 64-bit big-endian number of records.
3. For each record: unsigned 64-bit big-endian UTF-8 name byte length, name bytes,
   unsigned 64-bit big-endian text byte length, text bytes.

No newline, whitespace, comment, path or Unicode normalization occurs. The
caller must supply the full import closure; this fixture neither parses protobuf
nor discovers imports. The hash identifies source bytes, not semantics, generated
binding freshness, compiler flags, authentication, capability compatibility, or a
stable version range. Build identity and capabilities must remain separate.

Vectors cover empty text, multiple sources, non-ASCII UTF-8 text and a snapshot
of the existing transport probe schema. The Go test compares that snapshot with
`../computer-use-transport/proto/echo.proto` to flag drift. That schema is only a
probe, not the future broker API. Snapshot updates require explicit review.
Tests reject invalid/duplicate paths and empty bundles, check order independence,
nonmutation, rename/content/whitespace drift and unambiguous length framing.

## Offline tests

From this directory, using already installed tools (no provisioning):

```sh
mkdir -p .cache/go-build .cache/mod .cache/tmp
export GOTOOLCHAIN=local GOPROXY=off GOSUMDB=off GOWORK=off
export GOCACHE="$PWD/.cache/go-build" GOMODCACHE="$PWD/.cache/mod"
export GOTMPDIR="$PWD/.cache/tmp"
go test ./... -race -count=1 -timeout=30s
go test ./... -cover -count=1 -timeout=30s
python3 -B -m unittest -v test_fingerprint.py
```

All writable Go caches/temp files are fixture-local and ignored. Tests read only
fixture vectors and the existing probe source. No dependency downloads or native
store, OS permission or desktop access occur. Python bytecode writing is disabled.

Next gate: integrate a reviewed source-bundle fingerprint into generation and a
fake attachment negotiation once the component schema exists. Test stale/mismatched
attachments without killing/replacing an active broker; then build both generated
Go/C# consumers. These tests alone do not complete Phase 2 or prove Go/.NET wire
compatibility, production pairing, platform acceptance or remote executor trust.
