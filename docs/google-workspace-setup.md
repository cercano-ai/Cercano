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

1. Complete strict upstream startup and composed acceptance. The selected design
   is trusted host issuance metadata over an owned private local HTTP channel with
   an inherited prebound Unix listener, not an auth broker, tokeninfo authority or
   signing service. Reviewed private transport/metadata/launcher foundations and
   synthetic production-host MCP integration pass. An unactivated experimental
   real Tasks sample patch passes bounded direct-tool tests; this is not complete
   startup/login/refresh/persistence exclusion or an approved tool inventory.
   Bounded single Tasks sample MCP composition passes normally and under race,
   independently reviewed in `scratch/google-final-composition-review.md`; full
   upstream resource-server startup and production application composition remain
   engineering work, not accepted product/startup/tools inventory.
2. Wire production Google credential/session invalidation to the HTTP MCP host
   only after that contract is satisfied. The generic tested HTTP transport is
   not an enabled Workspace connection.
3. Approve the complete supported features and upfront scopes; obtain genuine
   application registration, consent branding and designated test users.
4. Obtain separate permission for live Google/keychain/browser/account acceptance.
5. Assess sensitive/restricted scope verification and any security assessment
   against the actual deployment and data flows, including cloud inference.

## CURRENT — bounded private foundations (2026-11-28)

Reviewed foundations: private transport `859123214639`, metadata/launcher
`bf28e21fd12c`. Actual production-host synthetic MCP integration passed normally
and under race using the canonical per-user temporary root with unchanged
production `PrivateAuthority`; original home ACL rejection is preserved, not
native-keychain acceptance. Parent fresh Google Workspace/credentials/MCP-host/
filelock race suites passed with both host and metadata Python opt-in env vars.

Installed MCP 2.3.0 per-message context propagation and durable distinct-request
proof resolve the earlier ordinary stateful request-response context limitation;
no blanket background/SSE/reconnect guarantee follows. Review corrections cover
token lifetime, numeric formatting, root/socket continuity, casefold headers,
raw bootstrap tracebacks, and experimental source provenance/destination/401 login
advice. Validation followed by pathname connect/unlink is not atomic; no absolute
same-UID sandbox is claimed.

The unactivated real Tasks sample patch records 30 guarded cases plus 4 prepare
tests, with normal/`-O` passes (optimized integration pass is parent-reported).
This is not full upstream startup, approved inventory, production wiring or release
readiness. **Bounded single Tasks sample MCP composition PASS: normal and race**,
independently reviewed in `scratch/google-final-composition-review.md`; full
upstream resource-server startup and production application composition remain
unaccepted. The selected local metadata design has no auth
broker/tokeninfo authority. See the [current evidence and exclusions](google-workspace-integration-limitations.md#selected-implementation-record-and-new-bounded-evidence-2026-11-28).
No tests were rerun for this documentation update; keep tools disabled.

### Final bounded verification reconciliation (2026-11-28)

Parent-reported full four-package race suites (`./internal/googleworkspace`,
`./internal/hostsvc/credentials`, `./internal/mcp_host`, `./internal/filelock`)
passed with all three opt-ins pointing at the existing venv Python:
`CERCANO_PRIVATE_HOST_PYTHON`, `CERCANO_PRIVATE_METADATA_PYTHON`, and
`CERCANO_PRIVATE_UPSTREAM_PYTHON`. An earlier combined run failed at missing-scope
child startup while the independent reviewer regenerated the shared strict-copy.
The exact original failure cause was not captured; concurrent preparation is not
a definitively proven cause. Three sequential race repetitions of the bounded
composition and a full sequential four-package race rerun passed. Concurrent
preparation/testing is unsupported; the upstream verification README requires
sequential-only runs. These are reported results, not tests rerun for this
docs-only reconciliation.

The independent final review (`scratch/google-final-composition-review.md`)
confirms only one real Tasks `list_task_lists` sample on a fresh test FastMCP app,
with production admission/private host transport and synthetic provider/Google
HTTP: normal and race PASS, not full product/startup/tools-inventory acceptance.
Full upstream resource-server startup and production application composition
remain engineering work. Scopes/tool inventory remain unapproved; live Google,
platform/keychain and release gates remain separate and blocked.

## Historical unchanged-source upstream verification (2026-11-28)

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
