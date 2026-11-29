# Google Workspace offline verification — 2026-11-28

## Scope and verdict

Credential coordination, identity/lifecycle, generic authenticated HTTP MCP, and
credential-free account RPC/UI slices are implemented. This is **not a usable
Workspace tool integration or release acceptance**. Production Google resolver /
session wiring and strict upstream adaptation remain blocked/incomplete. Actual
pinned upstream code has now executed with mocked Google boundaries: imports and
27 baseline tests pass; strict contract probes report 11 failures and 3 passes.
No live account, native keychain, browser or Workspace API acceptance was performed.
User-authorized project-local Python dependencies were provisioned; no system-wide
installation, push or landing is claimed.

Independent coordination and HTTP reviews and their regression fixes are recorded
in the limitations ledger. The final bounded RPC/UI source review found no blocking
defect. It checked empty credential-free requests, fixed server failure copy,
modal cancellation / stale-attempt rejection, pre-Connect topology guards and
explicit disabled-tools messaging. An earlier reviewer was stopped without a
verdict; its partial execution is not counted as a completed review.

Review limitations: unary client wrappers and initial Connect failures can return
raw transport errors. The current UI replaces these with generic copy, and no UI
credential leak was demonstrated; future callers must not assume all wrapper
errors are sanitized. Loopback does not prove physical same-desktop execution or
exclude forwarding/containers. Additive protocol shape was inspected, but
old-server interoperability and baseline/generated compatibility were not
independently exercised by the final reviewer. Successful lifecycle setup-action
provenance was not fully traced in that bounded review.

## Fresh verification after restart

All commands used `GOPROXY=off GOSUMDB=off GOTOOLCHAIN=local` on Darwin.

From `source/server`:

```text
go test -race ./internal/googleworkspace ./internal/hostsvc/credentials ./internal/secrets ./internal/filelock ./internal/mcp_host ./pkg/config -count=1 -timeout=90s
PASS: all six packages.

go test -race ./internal/server ./pkg/agentclient ./internal/mcp ./cmd/cercano -run 'Google|ProductionComposition|RetainedWorkScope|CoexistenceOrdinaryPaths' -count=1 -timeout=90s
PASS: server, agentclient and cmd/cercano; internal/mcp had no matching tests.

go test ./pkg/agentclient ./internal/mcp -count=1 -timeout=90s
PASS: both complete package suites.

go vet ./internal/googleworkspace ./internal/hostsvc/credentials ./internal/secrets ./internal/filelock ./internal/mcp_host ./pkg/config ./internal/server ./internal/mcp ./pkg/proto
PASS.
```

From `source/clients/cli`:

```text
go test -race ./internal/ui -run 'Google|Settings|Account' -count=1 -timeout=90s
PASS.
go vet ./internal/ui
PASS.
```

The Google settings regression was reproduced and fixed without weakening the
existing tests: permission selection remains first, the shorter Google account
label fits narrow layouts, and new coverage includes widths 30, 36 and 40.

Earlier `go vet ./pkg/agentclient` reported three lock-copy warnings in
`attachment_test.go:143`, `cloud_reauthentication_test.go:135` and
`tasks_test.go:85`. Delegated git inspection confirmed all three files exist and
are unchanged versus pre-UI HEAD `282d9584a7a76449e5199b900b34b77795312383`.
This is not a claim that the entire repository passes vet or tests.

## Pinned upstream runtime/probes — 2026-11-28

The earlier missing-dependency/runtime-not-executed state is superseded. The
[durable harness README](../verification/google-workspace-upstream/README.md)
contains exact public-source/Python artifact pins, frozen provisioning commands,
guard boundaries and interpretation. CPython 3.13.9 / uv 0.9.13 use unchanged
upstream `6df4ad5a9fd1209f1e946c12cdffa64226b5f694` and its committed `uv.lock`
(blob `0a1a4fb412d3ec60e27fa87572afe0e299c1c8e5`). Source-only frozen offline
sync with `--no-install-project` succeeds; the project-install attempt failed
offline because setuptools/wheel build requirements were not cached. Installed
wheel/build readiness is not established.

Recorded commands from the repository root (not rerun for this documentation update):

```sh
bash verification/google-workspace-upstream/run-offline.sh guard-check # exit 97, expected one DNS denial
bash verification/google-workspace-upstream/run-offline.sh imports     # exit 0, seven imports
bash verification/google-workspace-upstream/run-offline.sh tests       # exit 0, 27 passed
bash verification/google-workspace-upstream/run-offline.sh contracts   # exit 1, 11 failed / 3 passed
```

Imports, baseline and contracts each report zero guard-blocked events; contracts
have no setup errors. Actual upstream code runs with mocked identity, service and
store boundaries, not live Google or integrated Cercano/upstream HTTP. Failures
cover fabricated grants, synthesized/sliding expiry, JWT delegation, proxy refresh
recovery, raw expiry fallback and session-only scope fallback. Direct-helper
probes do not prove request-route reachability; JWT delegation does not prove JWT
acceptance. Passing controls cover invalid identity, closed provider and raw
non-refreshable/no-store conversion without proxy mappings. No whole-system
persistence, login/refresh, replay or lifecycle guarantee follows. The audit hook
is a bounded Python guard, not a native-code sandbox. Bounded independent review completed with sequential reruns: 27 baseline tests
passed, contracts had 11 failures / 3 passes, guard-check exited 97, and seven
imports passed. No blocking harness defect was found for sequential use. The
11 failures are overlapping probes, not 11 independent vulnerabilities. Missing
authoritative grant/expiry attestation does not prove live expired Google tokens
are accepted. Installed dependency files/hashes were not independently revalidated;
shared pytest basetemp requires sequential-only runs. See
`scratch/google-upstream-review.md` for the review and its limits. Ignored detailed reports: `scratch/google-upstream-runtime.md`
and `scratch/google-upstream-contract.md`.

## Remaining gates

- Executed pinned-source probes fail the strict actual-grant/expiry and exclusive
  token-ownership contract; no auth adaptation is implemented.
- Authoritative trusted grant/expiry/subject/client metadata and connection-generation
  binding remain unresolved security architecture requiring review. No new trusted
  attestation protocol, validation channel or topology is chosen; fail closed.
- Packaged installation and broader lifecycle/persistence contracts remain
  outstanding; bounded independent harness review is complete, not acceptance.
- Production Google-to-MCP identity/revision/session binding and complete
  client-to-Google-to-Workspace lifecycle acceptance remain incomplete.
- The complete supported-feature/scope inventory remains unapproved/incomplete;
  genuine registration, Google release requirements and separate live acceptance
  authorization are still required.
- Darwin mock/filesystem evidence is not native-keychain acceptance; Linux has
  compile evidence only, and unsupported Windows coordination fails closed.

See [limitations](google-workspace-integration-limitations.md),
[upstream audit](google-workspace-phase1-audit.md), and
[setup boundaries](google-workspace-setup.md).
