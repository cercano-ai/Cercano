# Opt-in private HTTP admission acceptance

From this directory, with the existing repository runtime (no installation):

```sh
go run -race main.go
../../scratch/google-upstream-runtime/venv/bin/python -I -B fixture.py guard-study
```

This standalone stdlib Go runner deliberately is **not** a global Go test or a
production launcher. It uses the exact inherited-descriptor protocol of
`mcp_host.StartOwnedPrivateHTTP`: parent-prebound AF_UNIX stream listener at
child fd3, fixed `READY\n` write pipe fd4, EOF-only owner read pipe fd5; parent
closes its listener copies immediately. It supplies a clean environment and
uses only the fixed dummy HTTP authority `private.invalid`, with a Unix-only
dialer, no proxy, no redirects, and bounded waits/requests. Run from this trusted
repository directory, not an attacker-writable working directory. Private
0700 directories / 0600 socket files are created here and removed after reaping.
It does not import production Go packages or test their resolver, namespace
scavenging, revision cancellation, or terminal readiness-state implementation.

`fixture.py` is an **explicitly synthetic** trusted static factory for real
FastMCP 4.1.4 / uvicorn 0.44.0 (version mismatch fails). It invokes the actual
Python admission core and inherited-listener library launcher. Its required
scope is static `synthetic.scope`; bearer and metadata arrive only in private
HTTP, never bootstrap arguments/environment/files. No upstream Workspace
adapter, OAuth flow, account, keychain, Google API, or real credential is used.
The tool checks admitted synthetic identity/grants/generation/revision and
per-use credential availability. Each HTTP attempt has a distinct memory-only
bearer, nonce, extra scope and issued-at value. Three tools in one stateful
session compare the current bearer hash, exact grants and issued-at with tool
arguments, check nonce consumption, and prove object identity with the current
admitted ASGI request; all earlier request objects must be inactive with empty
tokens. Expected tool arguments never supply credentials. A token-bearing tool
exception must be masked. A downstream ASGI wrapper checks that private headers
have been stripped. Lifespan startup has no request authority; the factory checks
that fd3–5 are noninheritable and closed after normal or failed launcher exit.

Tests exercise initialize, initialized notification, tools/list, tools/call,
DELETE, dead sessions, malformed/missing/duplicate metadata, body binding,
missing grants, expiry and unknown schema fields, owner EOF before/during/after
startup, unexpected owner bytes, child death, invalid/non-listening listener,
wrong control descriptor directions, failed factory, factory task cancellation,
and failed startup/shutdown lifespan. Failed startup must publish no READY;
bootstrap/cancellation/lifespan failures must exit nonzero and emit exactly
`private launcher failed\n`, without traceback or synthetic secret/error marker.
`run_private` is the trusted terminal process boundary, not a sandbox for a
factory that writes its own output. Owner EOF (including during delayed startup)
remains a successful shutdown, distinct from raised task cancellation.
Delayed-startup cancellation waits on an explicit synthetic lifespan marker
rather than a wall-time assumption. Output capture is synchronized; `-race` is
supported. Admission revocation is unchanged; no token/context cache is used.

The child audit hook is a separate bounded local-only guard, **not** a sandbox:
no connect/bind/DNS/sendto, non-Unix sockets, subprocess/exec, audited writes,
Workspace/Google imports or reads outside fixture/module/runtime (excluding
upstream) and narrowly enumerated system files. Asyncio's Unix self-pipe and
wrapping inherited descriptors remain allowed. MIME/system network probing is
disabled before FastMCP import. `guard-study` proves AF_INET/DNS/subprocess
attempts fail. No original upstream contract-runner guard is changed.

See `scratch/google-private-launcher.md` for exact executed results and limits.

## Cold Workspace bootstrap and current-source strict regressions

From the repository root, using the existing prepared runtime, run sequentially
(no preparation or installation needed for the current prepared copy):

```sh
scratch/google-upstream-runtime/venv/bin/python -B verification/google-workspace-private/cold_bootstrap_probe.py > scratch/google-cold-probe-promotion-evidence.json 2> scratch/google-cold-probe-promotion-stderr.log
scratch/google-upstream-runtime/venv/bin/python -B verification/google-workspace-private/cold_bootstrap_probe.py --tests > scratch/google-cold-probe-promotion-tests.log 2>&1
```

Paths inside the probe resolve from its repository location, not the working
directory. Decoy credentials are synthetic and created only under
`scratch/google-upstream-runtime/tmp`; all evidence/logs above stay in `scratch`.
Pre-import credential-read, write/process/network and forbidden-entry guards
remain active for cold bootstrap and the real app lifespan. Exactly one bind is
required and permitted: urllib3 `_has_ipv6`, AF_INET6, `::1`, port 0, once only.
It is a local capability probe, not outbound auth or a serving listener; no MIME
preinitialization, IPv6 substitution or dependency behavior hiding is used.

`--tests` first performs the same cold checks, then disables only the entry
profiler for intentional negative tests (the audit hook remains), and targets
`source/server/integrations/google_workspace/upstream_test_strict.py`. It loads
the prepared package identity/dependencies but redirects that package's search
path to current integration source, not the prepared test copy. Pytest plugin
autoload, cache, file logging and fd capture are disabled. This is bounded Python
instrumentation, not an OS sandbox or proof against arbitrary native code/unknown
credential names. It exercises no inherited host listener, live Google API, real
credentials or production policy approval. See
`scratch/google-cold-probe-promotion.md` for executed outputs and counts.
