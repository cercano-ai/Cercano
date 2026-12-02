# Combined gate follow-up — 2026-12-02

The isolated comparison at `20109254682a0b4e79b0838269b358aaaff99cce` includes the dispatch sink correction and the installed-callback fixture correction. It is not a passing landing gate. Delegated verification on Darwin/arm64, Go 1.26.3, reports:

| Check | Exit | Scope |
|---|---:|---|
| Server `go test -json ./... -count=1` | 1 | 11 failing packages, 38 failed test/subtest events, 51 skips |
| CLI `go test -json ./... -count=1` | 1 | 1 failing package, 2 failing tests, 5 skips |
| Production server and CLI builds | 0 / 0 | No development codesigning |
| Explicit ordinary-close bridge, normal and race | 1 / 1 | Worker socket not ready, before close |

Runs were sequential in separate private homes with credentials and external network disabled. The fixture sandbox allowed loopback with a supplemental deny list; it was not a separate network namespace. Exact expanded commands, exits, comparison and skip IDs: `/private/tmp/lc.2hm0US/logs/`. The 28 failed server test/subtest IDs shared with baseline do not establish common causes. The full suites did not rerun after the subsequent fixture checkpoint.

## Distinguish two socket failures

* **Ordinary-close bridge:** An out-of-allowlist Unix socket bind was reproduced; placing the fixture under a private permitted root fixed the focused journey. At `88d7c74e03c9`, the explicit journey passed normally and with the CLI, bridge and copied worker race-instrumented, without skips. See [ordinary-close-bridge-isolation.md](ordinary-close-bridge-isolation.md). No change to sandbox permissions, timeout, production code or client credential checks. This does not supersede the full-suite exits above.
* **Installed callback `ledger-read`:** In `server.jsonl:33150–33157` the successor timed out in `DialAuthenticatedPinnedSession`, **after** source worker reaping, durable release, replacement ownership and listener bind, but **before** `ResumeConversation`. All 160 isolated attempts on the same archive and sandbox passed, including 128 with gRPC warning logging. The original trace did not record the destination port or underlying dial error. The cause remains unknown; observed port denials in other fixtures do not prove this was a denial. Do not lengthen a timeout or change lifecycle policy on this evidence.

The ignored-cancellation summary-provider probes remain red. The outstanding provider and its callbacks are not joined; do not release ownership on cancellation alone. The explicit journey uses synthetic inference, not a stuck provider, a live service or an installed terminal. Nothing in these runs grants termination authority or demonstrates the cause of a past live incident.
