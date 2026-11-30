# Google Workspace connection: implementation and setup gates

This feature is **not ready for live use or release**. A policy-bound resource-only
factory and optional Lifecycle-owned tool runtime exist for explicitly selected
offline tools. No private runtime, approved policy, registration or scopes ship
enabled by default. Connecting credentials does not enable tools.

The [support ledger](../verification/google-workspace-policy/support-ledger.json)
at `0e6ce6707cf0` records **20 constrained offline source/host tool IDs** and
**64 target-app deferrals, 33 wider-service deferrals and one excluded auth ID**.
The [strict support table](google-workspace-strict-support.md) defines the exact
selected branches and literal grants. The 20 are a ceiling across separate
checkpoints, not a single installed or live catalog. No additional Slides,
Calendar or Sheets work is accepted beyond the already pinned branches.

The twentieth ID, [`gmail.gmail_tools.draft_gmail_message`](google-workspace-strict-support.md#create-one-recipient-free-gmail-draft),
creates one recipient-free draft via `gmail.users.drafts.create`. Explicit
selection and literal `https://www.googleapis.com/auth/gmail.compose` in both
host-approved and actual granted scopes are required. It sends no mail and does
not replay an ambiguous write. Source `c52dea4a` and synthetic host `edd0fae3`
plus the withheld-issuer-grant case `67afae09` are offline evidence only, not
installed or live Gmail evidence.

The [reviewed `installed19` fixture](google-workspace-strict-support.md#authority-and-accounting)
at `d5cf2351` adds only `gtasks.tasks_tools.get_task` to pinned `installed18`
(`a603bb17`). Retained normal/race passes cover the exact 19-tool shell catalog
and cleanup without dispatch, and direct dispatch with synthetic final HTTPS:
one bodyless Tasks GET per approved success or reset case, with no replay.
Without literal `tasks.readonly`, both modes reject initialization, not an
individual tool call. The fixture contains no Gmail draft; the 20th source/host
ID does not establish `installed20` evidence. `original5` remains the package
harness default, not a default product runtime.

Earlier fixtures remain distinct: `installed16` (`866be5dfcde8`) includes neither
Drive metadata nor Sheets add; [installed17](google-workspace-offline-verification.md#installed17-drive-package-checkpoint)
(`02bdd4a82755`) adds Drive metadata only. Its shell checks the exact catalog and
cleanup without dispatch; direct tests Drive GET/PATCH with synthetic final
HTTPS. Missing `drive.file` blocks initialization in both modes, not a per-tool
denial. [Installed18](google-workspace-offline-verification.md#installed18-sheets-package-checkpoint)
adds only the pinned Sheets tab-creation branch.

These fixtures do not establish production or portable installation. The root
project 2.7.1 / editable lock 2.4.2 mismatch and dependency license-file gaps
remain open. Native/platform acceptance, genuine registration, human approval of
exact scopes, Google verification/assessment and separately authorized live
acceptance remain gates. Keep activation disabled by default.

See the [provisional release-readiness report](google-workspace-release-readiness.md)
for responsible roles, required evidence and blocked external/deployment gates.
It is not full Phase 5, live acceptance, release approval or activation authority.

## Historical bounded resource/application checkpoint (2026-11-28)

At this checkpoint the strict policy-bound `workspace_app.py` factory served only the real patched
Tasks v1 `list_task_lists`, exactly `tasks.readonly`. Actual opted-in owned-host
and Lifecycle/catalog integration passed normally and under race with fake Google;
final independent Go re-review passed after the cancellation fix. Lifecycle owns
runtime/catalog cleanup and fresh revision-bound admission. No default runtime or
policy approval exists; the complete feature/scope inventory remains unapproved.

Final resource re-review records **48 strict tests** and an unsuppressed cold probe:
exactly one permitted urllib3 IPv6 `::1:0` local capability bind, **not outbound
traffic or a serving listener**, no forbidden events. This replaces literal
zero-bind wording. Current UID/root trust and Python instrumentation are not an
OS/native sandbox; home ancestor ACL rejection is preserved. Native keychain,
platform runtime, packaging, genuine registration, scope approval and separately
authorized live/release acceptance remain gates.

The modal whitelists upstream `ready`, `setup-required`, `unavailable` and legacy
`disabled`; unknown states fall to UNAVAILABLE. Settings directs users to the
account modal, not an always-disabled claim. Credentials do not imply readiness.

The earlier separate-slices-only/no-integrated-client-flow claim is superseded by
`scratch/google-client-acceptance.md` (latest closure): actual client Connect and
synthetic OAuth callback/exchange into an isolated coordinated store, explicit
strict runtime startup, permission-denied/allowed agent tool-loop resource journal,
and active refresh with distinct tokens/new revision. Stale generations reject
without replay and drain before explicit restart; reconnect/disconnect invalidate
cached handles. Restart is ONLY in-process reconstruction over a retained memory
backend/coordination root, not durable native/process restart. Deterministic
before-tools/list-response cancellation/drain, bounded ready-child exit/no-restart,
client-only OAuth-stream Close and bounded FIFO cleanup also have focused evidence.
Final independent re-review completed **PASS with bounded caveats** in
`scratch/google-client-acceptance-rereview.md`: independently rerun focused normal
PASS 12.323s and race PASS 14.537s; parent-reported offline
`go vet ./internal/server` exited 0. Exact recorded commands are in the verification
link below; no broad-suite, full Phase 5 or release acceptance is implied.
Refresh-triggered cleanup is asynchronous; explicit old-owner Close establishes
drainage before restart, not immediate post-refresh drainage. Shutdown's final
process bound is the 90-second test timeout, not a timeout on every Close.
Ready-exit evidence does not assert numeric exit status or long-duration no-respawn;
historically the post-disconnect handle was already stale after reconnect. That
limitation is superseded by `scratch/google-ready-disconnect.md` and its independent
review: normal **14.145s**, race **15.000s** PASS (earlier 12.323s/14.537s results
remain historical). A fresh ready current handle succeeds through the strict tool
loop and revision admission before actual client `DisconnectGoogle` removes local
credentials. Without owner Close, disconnected/nonready status, empty catalog and
bounded artifact drain follow (`transport.lock` allowed). The changed-revision,
logged-out empty-payload tombstone and former active revision both reject admission;
the formerly working handle errors without resource or refresh replay. Exact
commands/environment are retained in the offline verification record. This is
idle-ready eventual cleanup, not in-flight cancellation or process-table proof.
Issuer fakes are not complete OAuth-input validators, artifact checks are not a
provenance audit, and exhaustive issuer-response/publication interleavings remain
unverified.

The parent marked Phase 3 lifecycle tests done only for bounded one-tool offline
coverage, like Phase 1's trusted-factory contract closure, not full inventory,
product or live acceptance. Phase 3 upstream activation and Phase 6 human scope
approval/assessment remain blocked. The concrete next prerequisite is human
supported-feature/exact-scope selection, genuine registration and explicit
authorization for future additional installs/native/live work; assessment needs
actual deployment/provider dataflow. This one-tool checkpoint used the existing
venv rather than an installed-wheel runtime; later offline fixtures do not
establish production packaging or installation.
User-approved **option 2 only** [upstream packaging validation](../verification/google-workspace-upstream/packaging.md)
built, offline-installed with existing dependencies and statically verified the
unchanged upstream 2.7.1 wheel on Darwin arm64. Independent review passed **101
wheel RECORD rows** and offline `uv pip check` (**110 packages, all compatible**).
This supersedes the historical missing-setuptools/wheel failure only for that
bounded artifact. Scopes remain unapproved; release packaging/activation and live
gates remain blocked. Canceled handles fail, but post-list atomic
registration exclusion remains unproven; the generic visibility gap is neither a
new demonstrated security bypass nor solved.
Post-list atomic exclusion remains unproven, and the historical intermittent
startup failure's root cause remains unknown, not fixed by assertion. Native
bootstrap/browser/keychain, durable process restart, packaging/platform, full
upstream startup, broad product/tool approval, live readiness and default activation
remain gates. Earlier records remain historical, superseded only within this
bounded offline slice.

See [current evidence and residual limits](google-workspace-integration-limitations.md#current-bounded-resourceapplication-checkpoint-2026-11-28)
and [recorded verification](google-workspace-offline-verification.md#current-bounded-resourceapplication-checkpoint-2026-11-28),
including `scratch/google-resource-server-rereview.md`,
`scratch/google-private-application-rereview.md` and
`scratch/google-private-ui-state.md`. No tests were rerun for this docs-only update.

## Earlier slice records — historical, superseded where noted

The records below retain their original evidence boundaries. Any statement that
application/factory wiring is absent, tools are always disabled, or only a fresh
test app was composed describes that earlier checkpoint, not current source.
The current checkpoint above takes precedence; it does not grant live approval.

This feature is **not ready for live use or release**. Cercano's account lifecycle
and Connect Google surfaces are implemented for offline verification. Workspace
tools remain disabled: the pinned community server does not yet meet the required
strict access-token-only contract, and production Google-to-MCP binding is not
installed. Connecting account credentials is not the same as enabling tools.

## User surface and setup (read with current readiness checkpoint)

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

## Earlier acceptance and release checklist (superseded by current checkpoint)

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

## Historical checkpoint — bounded private foundations (2026-11-28)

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

### Earlier bounded verification reconciliation (superseded checkpoint)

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
historical source-only readiness (`--no-install-project`); offline packaged
installation failed then because build requirements were absent from cache.
That historical failure is superseded only by the bounded unchanged-upstream
[packaging result](../verification/google-workspace-upstream/packaging.md) in the
current checkpoint above, not strict-adapter or release acceptance. No system-wide
environment change is required or claimed.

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
