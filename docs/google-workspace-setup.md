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

1. Implement/isolate the strict upstream authentication patch and test it against
   the pinned source and resolved dependencies: actual grants/expiry/identity,
   no alternate credential source, no independent login/refresh/persistence.
2. Wire production Google credential/session invalidation to the HTTP MCP host
   only after that contract is satisfied. The generic tested HTTP transport is
   not an enabled Workspace connection.
3. Approve the complete supported features and upfront scopes; obtain genuine
   application registration, consent branding and designated test users.
4. Obtain separate permission for live Google/keychain/browser/account acceptance.
5. Assess sensitive/restricted scope verification and any security assessment
   against the actual deployment and data flows, including cloud inference.

No dependencies were installed, Google accounts accessed, or changes pushed or
landed during the offline work. See [limitations](google-workspace-integration-limitations.md)
and the [pinned source audit](google-workspace-phase1-audit.md) for evidence and
owners. Offline component/integration tests do not establish complete end-to-end
Workspace acceptance or production readiness.
