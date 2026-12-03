# Computer use via Cua: review and working plan (2026-12-03)

This doesn't replace `spec.md` or `plan.md`. It is a plain-language snapshot of where the
effort stands, what I'd change, and a step-by-step plan we can work through together.
Each step should end with something you can watch working in the pilot environment.

## 1. Where things stand

**Branch:** `origin/feat/computer-use-components`. The branch named in the effort,
`efforts/cua-computer-use-integration`, doesn't exist; only planning checkpoints with that name reached main.
Local worktree: `.worktrees/cua-computer-use`. The branch is 73 authored commits over
2026-11-27 to 30, all in a new, isolated `source/computeruse` module plus `verification/`,
`release/cua` and effort docs. **It merges cleanly with current main and changes nothing in
`source/server` or `source/clients`.**

| | Size |
|---|---|
| Product Go code (excluding generated) | ~5k lines |
| Go tests | ~8.8k lines; all pass with `-race` on Go 1.26.6 |
| Python/C# verifiers and .NET consumers | ~4.5k lines |
| `verification/` scaffolding | ~7.7k lines |
| Effort docs | ~2k lines |

What exists, bottom-up:

- **Contract:** a "development" gRPC proto with Go and C# bindings. It covers **observation only**:
  observe, status, fetch, acknowledge, cancel and readiness. It has no actions yet.
- **Broker core:** an in-process `Core` with operation records, duplicate suppression, late-result
  rejection, cancellation, control leases, single-use screenshot "capture" tickets and click
  admission checks. Everything runs against fake backends.
- **Cua backend:** launches `cua-driver mcp --embedded --socket …` with telemetry and update opt-outs enforced,
  makes one allowlisted call (`get_window_state`) and decodes it safely into PNG, accessibility tree and
  capture metadata. Click and type **request builders** and an action-report decoder exist, but
  **nothing executes them**.
- **Local authentication:** the approved design is pinned mutual TLS with keys in the Keychain. The crypto
  core and handshake are implemented and unit-tested. Native .NET TLS trials on macOS crashed in all
  three recorded runs, and the cause is not known.
- **Native trials:** one disposable observation of macOS session and peer identity metadata.
  No screenshot or input has gone through the branch's code before today.

What does **not** exist: a broker executable, any action route, any CLI integration, packaging,
or any way for a person to try it. All checkboxes for Phases 5 to 9 are open, and Phase 7 (the local milestone) has none ticked.

## 2. Audit

### Where I agree

- **One shared broker per desktop session, with a gRPC contract and generated Go and C# clients.** This is the right shape
  for the CLI and Avalonia to share one desktop without fighting over it.
- **Cua as a private helper behind a Cercano-owned adapter.** No Cua syntax leaks to clients,
  so the backend can be replaced later.
- **Desktop consent kept separate from workspace consent and per-operation approval.** Truthful outcomes
  (accepted / delivered / verified / unknown), no replay after a lost response, and no silent fallback to
  another machine. These are the right correctness rules for computer use.
- **macOS first, Windows deferred.** An isolated module that doesn't disturb main.
- The code is careful and well tested within its scope.

### Where I disagree, or would change course

1. **There is no walking skeleton.** After about 73 commits nobody can watch the system observe or click anything.
   The work went deep on every lower layer (leases, capture tickets, admission, retention)
   before any end-to-end path existed. That makes it hard to tell whether the abstractions fit the real driver.
   I'd invert this: build a thin working path first, then harden it.
2. **The local-auth work is on the critical path too early.** Pinned mTLS with the Keychain is a sound *release*
   design. The threat it addresses is real: another process running as the same user borrows the broker's
   macOS privacy grants. But the .NET TLS crash now blocks everything behind it. Cheaper interim protection
   would carry us until release: a socket in a 0700 directory, a peer-UID check, and a per-client token. Keep it behind the existing resolver seam
   so mTLS slots in later. (Decision D2.)
3. **Cua has moved on since the pin.** The request builders cite Cua 0.59.1 source. This machine has **0.69.2**,
   which now includes much of what we're rebuilding: permission modes (`standard`, `bounded`,
   `unrestricted`), narrow-only **capability manifests** (a tool allowlist enforced by the driver),
   lifecycle sessions, an on-screen agent cursor, virtual agent displays, `run_steps`, and window-frame
   readback. We should re-baseline on the current driver and use these features as defence in depth, rather than duplicating them. (Decision D3.)
4. **A composition gap.** Embedded `mcp --socket` needs a `cua-driver serve --embedded` daemon on that
   socket, and nothing on the branch starts one. The pilot does it now. Who owns that daemon belongs in the broker design.
5. **Permission attribution is the real platform risk, and the pilot now shows it live.** Run from the
   `Cua Spaces.app` bundle, the driver reports `responsible_bundle_id: com.trycua.spaces.macos`, so macOS
   charges the grants to Cua Spaces, not to Cercano or the terminal. The shipped product will need a
   signed Cercano app identity that owns the grants. This deserves an early spike, not a late one.
6. **The process and its docs weigh too much.** Each micro-step adds a hedged evidence document and an
   "independent review". The plan marks nearly everything `[~]`. It's very hard for a human to tell what works.
   I suggest one short living status table, with each milestone checked by a demo plus tests.
7. **The tooling is brittle.** `scripts/verify.py` refuses to run unless Go is **exactly 1.26.3**. This machine has 1.26.6.
   It should accept any 1.26.x.

**Overall:** keep the architecture and the existing code, and change the order of work. Build a vertical slice to a
working local demo first, and harden it in place.

## 3. Pilot environment (built today)

See `source/computeruse/pilot/README.md`. In short:

```sh
cd source/computeruse
pilot/pilot.sh build && pilot/pilot.sh doctor
pilot/pilot.sh target start && pilot/pilot.sh windows <pid>
pilot/pilot.sh observe <pid> <window_id>   # branch code end to end
pilot/pilot.sh state                       # target's own record of what happened
```

**Verified today:** `doctor` started a private daemon, reported permissions and screen size, and cleaned up.
`observe` ran the branch's real code (`mcpstdio.NewProcess` → `cua.ExecuteWindowObservation`) against the
live 0.69.2 driver and the target window. The result was honestly `partial`/`degraded` because no
Screen Recording or Accessibility grant exists yet. The decoder accepted 0.69.2 output.
**Not yet verified:** a real screenshot or tree, which needs grants (D1), and any action.

## 4. Decisions for you

| # | Question | My recommendation |
|---|---|---|
| D1 | Which app should hold the macOS grants while we pilot? | Use a bare copy of `cua-driver` (`CUA_DRIVER=~/.cercano-pilot/bin/cua-driver`) so the grants belong to your terminal. That keeps Cua Spaces out of it. Alternatives: grant Cua Spaces, or install the standalone CuaDriver.app. The product question (a signed Cercano app) is step 6. |
| D2 | Interim local auth for the dev broker? | 0700 socket dir, peer-UID check and per-client token, behind the existing resolver interface. Keep mTLS and the Keychain as the release gate. Park the .NET TLS crash until then. |
| D3 | Re-baseline on Cua 0.69.x and lean on its permission modes and capability manifests? | Yes. Run the helper in `bounded` mode with a capability manifest listing only the tools we wrap. |
| D4 | Lighter process: one status table, a demo per milestone, relaxed Go pin? | Yes. |
| D5 | The spec forbids any "model-driven host-local path" until execution-location routing lands, which means no agent uses computer use until that effort finishes. | Reconsider. Allow a local-only agent path (executor = this machine) behind a dev flag, so we can learn from real model use early. This is a spec change, so it's your call. |
| D6 | The branch belongs to another contributor. Do we commit to it and push to `origin/feat/computer-use-components`, or work on a branch of our own and open PRs into it? | Ask the author. Until then, local commits only. |

## 5. Plan: thin slices, each ending in a demo

Each step: implement → tests → **pilot demo you can run** → short status update.

| Step | Goal | Demo you can run | Maps to plan phases |
|---|---|---|---|
| **0** ✅ | Pilot environment | `doctor`, `observe` against the target | — |
| **1** | Real observation | After D1: `observe` writes a real `screenshot.png` and `tree.md` of the target. Re-pin evidence to 0.69.x and relax the Go pin. | 4 |
| **2** | First real action through product code | `click` from the pilot: one execute path (click builder → exchange allowlist adds `click` → `DecodeActionReport`). Success means `state` shows `presses: 1`. Then `type` (text appears in `state`). The outcome distinguishes "driver reported" from "independently verified". | 4 |
| **3** | Runnable broker | A `computeruse broker` executable serving gRPC on a local socket. It owns the Cua daemon, composes `Core` + `cuabridge` + backend, uses D2 auth, and adds action RPCs to the dev proto. The pilot switches to talking gRPC. Demo: two pilot clients at once, lease contention, first client exits and the second keeps working. | 2, 3, 5 |
| **4** | Approval and visible control | A per-action approval prompt in the pilot, an on-screen indicator (Cua agent cursor) and a working **stop**. Revoking a grant mid-sequence refuses the next action. | 3, 5 |
| **5** | CLI integration | `cercano-cli` discovers and launches the broker, onboards permissions and shows control status. A `/computer` command runs observe, click and type locally. | 5 |
| **6** | App identity spike | A minimal signed `.app` wrapping the broker, so macOS grants belong to Cercano. Check that grants survive rebuilds and upgrades. This is the riskiest platform question, so we take it before packaging. | 4, 6 |
| **7** | Agent loop (if D5 approved) | The model sees screenshots and proposes actions; the user approves each one. Local machine only. | (new) |
| **8** | Hardening to release | mTLS and Keychain (fix the .NET TLS crash), retention and restart recovery, adversarial security review, packaging (Homebrew), install, upgrade and uninstall. | 3, 6, 7 |
| **9** | Conversation routing | Integrate with the execution-location effort (selected-machine routing, vision destination). | 8, 9 |
| later | Windows, Avalonia/.NET consumer acceptance | | 4, 7 |

Steps 1 and 2 are small and can start now. Step 1 only needs D1. Step 3 needs D2.
