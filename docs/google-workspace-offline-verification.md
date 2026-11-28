# Google Workspace offline verification — 2026-11-28

## Scope and verdict

Credential coordination, identity/lifecycle, generic authenticated HTTP MCP, and
credential-free account RPC/UI slices are implemented. This is **not a usable
Workspace tool integration or release acceptance**. Production Google resolver /
session wiring, strict upstream adaptation and executable upstream contract tests
remain blocked/incomplete. No live account, native keychain, browser or Workspace
API acceptance was performed. No dependencies were installed; nothing was pushed
or landed.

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

## Remaining gates

- The pinned upstream source fails the strict actual-grant/expiry and exclusive
  token-ownership contract; its necessary patch is not implemented.
- Probed Python environment lacks fastmcp, google.auth, googleapiclient and httpx.
  Source audit and mock SDK servers do not replace upstream runtime testing.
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
