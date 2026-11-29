# Google Workspace connection: implementation and setup gates

This feature is **not ready for live use or release**. Cercano's account lifecycle
and Connect Google surfaces are implemented for offline verification. Workspace
tools remain disabled: the pinned community server does not yet meet the required
strict access-token-only contract, and production Google-to-MCP binding is not
installed. Connecting account credentials is not the same as enabling tools.

## Current user surface

In CLI Settings, use **Google account** under **Google Workspace** to inspect
status, connect/reconnect, or disconnect. Without approved application setup the
surface reports setup required; it does not open the browser or secret store.
Reconnect uses a fresh consent flow. Disconnect distinguishes local removal from
unconfirmed remote revocation. Previously issued access tokens may remain usable
remotely even after local logout. Google consent does not approve individual tool
actions or change Cercano's permission mode.

## Required setup — not authorization to perform it

Keep the default disabled configuration until all applicable prerequisites are
satisfied:

```yaml
google_workspace:
  enabled: false
```

The host configuration supports a stable application-controlled `connection`,
genuine Cercano Desktop OAuth `client_id` and installed-app `client_secret`
metadata, `topology: same-desktop`, and an explicitly approved `scopes` list with
`scopes_approved`. No client registration or scopes ship as defaults. The complete
feature/tool/scope inventory needs human approval, including explicit `openid`
and `email` identity scopes. Do not copy the read-only audit candidate as a final
supported-feature decision. Do not configure refresh/access tokens in these
fields or in MCP configuration, arguments or ordinary environment values.
Desktop client-secret metadata is public installed-application metadata, not a
user credential or a substitute for genuine registration ownership. The boolean
approval field records operator configuration; it is not proof of a human release
approval. Configuration changes currently require an agent restart.

Cercano stores grants through its native secrets API. The Google-only adapter
requires a private stable coordination directory and rejects legacy/unrecognized
records rather than migrating them silently. Credential refresh/reconnect/logout
use revision fencing; storage failures withhold new access tokens. Rotation followed
by persistence failure can require reauthentication.

## Platform and topology limits

- Browser and agent must share the desktop. Explicit existing-server/remote CLI
  connections, including explicitly chosen loopback addresses, refuse sign-in
  before the Connect request. Remote status/disconnect use the existing RPC
  authentication boundary.
- The server also rejects nonloopback peers for Connect. Loopback is not proof of
  physical co-location: local forwarding/proxies and containers are unsupported.
  No callback relay or topology attestation is provided.
- The Google coordination path is runtime-tested on Darwin with mocks/temp
  directories, not real keychain/account acceptance. Linux has cross-compilation
  checks only. Windows/other unsupported platforms fail closed pending audited
  native authority checks; unrelated provider credentials are unchanged.
- Symlinked or ACL-bearing authority paths can be rejected conservatively. Do not
  relax permissions to get past a setup error. Network filesystem lock semantics
  and arbitrary malicious same-user processes are outside the tested boundary.

## Remaining acceptance and release work

1. Review and resolve the authoritative trusted grants/expiry/identity metadata
   source and connection-generation binding security architecture before adapting
   authentication. No new attestation protocol, validation channel or topology has
   been chosen. Then implement/isolate the strict upstream patch and test actual
   grants/expiry/identity, alternate credential exclusion and no independent
   login/refresh/persistence. No auth adaptation has been implemented.
2. Wire production Google credential/session invalidation to the HTTP MCP host
   only after that contract is satisfied. The generic tested HTTP transport is
   not an enabled Workspace connection.
3. Approve the complete supported features and upfront scopes; obtain genuine
   application registration, consent branding and designated test users.
4. Obtain separate permission for live Google/keychain/browser/account acceptance.
5. Assess sensitive/restricted scope verification and any security assessment
   against the actual deployment and data flows, including cloud inference.

## Local upstream verification status (2026-11-28)

User-authorized project-local CPython 3.13.9 / uv 0.9.13 and frozen upstream
`uv.lock` now support source imports and tests at pin
`6df4ad5a9fd1209f1e946c12cdffa64226b5f694`. Earlier absent-dependency/no-runtime
observations are superseded. Seven imports and 27 upstream baseline tests pass;
strict desired-safe probes yield **11 failed, 3 passed**, not acceptance. This is
source-only readiness (`--no-install-project`); offline packaged installation
failed because build requirements were absent from cache, not a successful wheel
install. No system-wide environment change is required or claimed.

The [durable harness README](../verification/google-workspace-upstream/README.md)
provides exact pins and provisioning. From the repository root, recorded commands
are `bash verification/google-workspace-upstream/run-offline.sh imports` (exit 0),
`tests` (exit 0; 27 passed), `contracts` (exit 1; 11 failed / 3 passed) and
`guard-check` (expected exit 97; one denied DNS event). The other modes have zero
blocked events. Actual pinned code executes against mocked Google identity,
services and storage; direct-helper probes do not establish integrated HTTP route
reachability, full persistence/lifecycle exclusion or live behavior. The Python
guard is not an OS/native sandbox. Bounded independent review completed with
sequential reruns reproducing 27 passed, 11 failed / 3 passed, guard exit 97 and
passing imports; no blocking harness defect was found for sequential use. The
failures overlap, not 11 independent vulnerabilities; absent authoritative
attestation does not prove live expired Google tokens are accepted. JWT delegation
is not JWT acceptance. Installed dependency files/hashes were not independently
revalidated, and shared pytest basetemp requires sequential-only runs. See
`scratch/google-upstream-review.md`. Detailed ignored reports are
`scratch/google-upstream-runtime.md` and `scratch/google-upstream-contract.md`.

No Google accounts were accessed or changes pushed or landed in this work. See
[limitations](google-workspace-integration-limitations.md) and the
[pinned source audit](google-workspace-phase1-audit.md) for blockers and owners.
Offline probes do not establish complete end-to-end Workspace acceptance or
production readiness. Keep tools disabled and production binding absent.
