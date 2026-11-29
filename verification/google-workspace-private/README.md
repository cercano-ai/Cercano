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
