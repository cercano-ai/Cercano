# Isolated computer-use onboarding state fixture

Implements the bounded state slice in `efforts/cua-computer-use-integration/onboarding.md`, section 5. **Not production authentication, credential storage, or security acceptance.** Standard library only; module Go version 1.26.0 matches the transport fixture. The transport fixture and production code are unchanged.

## Run offline

From this directory, with an already installed compatible Go toolchain and race support:

```sh
mkdir -p .cache/go-build .cache/mod .cache/tmp
export GOTOOLCHAIN=local GOPROXY=off GOSUMDB=off GOWORK=off
export GOCACHE="$PWD/.cache/go-build" GOMODCACHE="$PWD/.cache/mod"
export GOTMPDIR="$PWD/.cache/tmp"
go test ./... -race -count=1 -timeout=30s
go test ./... -cover -count=1 -timeout=30s
```

No provisioning, downloads, installation or Git commands are required. Build/module/temp caches are fixture-local and ignored. Tests contain only memory fakes; there are no network, native credential, OS permission, desktop, transport, filesystem persistence or fallback implementations. Go itself writes build caches; the model does not store credential files. Disposable `.cache/` can be removed after tests exit.

Observed on 2026-11-27 with `go version go1.26.3 darwin/arm64`: focused race run **PASS** (`ok onboardingfixture 1.238s`); coverage run **PASS**, **88.5% statements** (`0.382s`). These are state tests on macOS, not native macOS or Windows acceptance. Race success does not establish concurrent storage transaction safety.

## State and policy

- Enrollment, desktop grant, consent transaction, OS readiness and runtime attachment are distinct records. One synthetic consent assertion binds the exact transaction/client/desktop/scope; enrollment does not imply a grant. The assertion source is a trusted **test port**, not acceptance of a caller's UI claim.
- `Enable` only provisions a genuinely absent identity, after explicit consent. Denial is retained and cannot be reset by reconnect/enable. Existing missing, locked, denied, corrupt and unavailable credentials do not cause replacement. Backend diagnostics are suppressed; synthetic handles redact ordinary and Go-syntax formatting.
- Commit order is pending consent record, synthetic credential, enrollment, grant, completion. Pending state disables attachment and operations even if a grant write succeeded. Every write failure returns failure. Reconstructing the coordinator simulates restart; memory store snapshots stand in for durable records. Recovery finishes only the recorded exact transaction without a new decision or enlarged scope. A missing authorization record cannot be reconstructed from completed enrollment.
- Revocation advances the enrollment generation and clears pending work before writing the revoked grant. Thus a failed second revocation write still invalidates old grants/attachments. A failed first write cannot promise durable revocation; failure is returned and the caller must retry. Revocation/denial remain sticky. An explicit re-enable ceremony after revocation is intentionally not implemented.
- Lifetime is **mandatory injected test policy**, with no zero/default accepted: `RuntimeOnly` keeps pairing but disables old grants and pending consent after restart; `RetainAcrossRestart` permits exactly the retained grant and exact interrupted transaction. Neither is a production policy recommendation. Grant expiry, policy migration and real user/session lifecycle are not modeled.
- Fresh synthetic incarnation and attachment IDs are issued after restart; old attachments never authorize. Allowed scope is the intersection of requested scope, local policy, exact grant and OS-available capabilities, with an explicit Ready state required. Newly available OS capabilities cannot enlarge consent. OS-required actions are separate from application consent, never auto-satisfied.
- Separate client IDs, handles and desktop constraints are checked against enrollment and attachments. Clients cannot substitute another handle, attachment or grant. Status exposes no grant contents for a mismatched identity; there is no operation-result API. Remote executor/conversation authorization is explicitly unsupported.

## Bounds

IDs and handles are deterministic synthetic strings, not keys, unpredictable nonces, signatures or possession proofs. Client arguments are test inputs, not authenticated principals. This does **not** prove cryptographic security, bootstrap trust, replay resistance, arbitrary same-user process isolation, OS store ACLs, production secret handling, crash durability, anti-rollback, operation approval, input recovery/replay safety, or host/executor authority. No remote auth implementation is attempted.

The coordinator serializes its own calls; injected memory stores copy records. Stores are used serially across reconstructed coordinators, not concurrently by multiple broker processes. Failure injection models failure immediately before each of five commit boundaries; it does not simulate torn writes, ambiguous successful writes returning errors, or filesystem power loss. Tests additionally cover restart after completed commit, revocation defeating pending recovery, a failed revocation ledger write, missing grant state, no reprovisioning, credential error redaction, scope intersection, both lifetime policies and two-client isolation. No operation execution, native permissions or production adapters are included.
