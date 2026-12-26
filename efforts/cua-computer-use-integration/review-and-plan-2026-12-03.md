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
pilot/pilot.sh target start                # prints pid + window_id
pilot/pilot.sh observe <pid> <window_id>   # branch code end to end
pilot/pilot.sh state                       # target's own record of what happened
pilot/pilot.sh deploy <host> / remote <host>   # second Mac over an SSH-forwarded socket
```

**Verified:** with the pinned 0.73.0 driver, `observe` returned a real screenshot and accessibility tree
through the branch code. Through a socket relay standing in for SSH, dev-path click and type changed the
target's state as intended: `presses: 1`, `text: "hello from cercano"`.
**Not yet verified:** a real two-machine run, and any action through product code (step 2).

## 4. Decisions

Settled by the user on 2026-12-03:

- **D1 – driver dependency.** The pilot never uses another app's driver copy (such as Cua Spaces). It uses the
  pinned upstream release in `release/cua/cua-driver.lock.json`: `cua-driver-rs` 0.73.0, the bare
  `darwin-universal-binary` asset, checked against its SHA-256 and code signature. That's the form a host app embeds.
- **D2 – auth.** None for now. Don't spend effort on local auth until the slices work.
- **D6 – branch.** Commit to the branch locally. **Don't push** until the user has validated.
- **Remoting.** Pilot it with a second Mac (see the pilot README: an SSH-forwarded daemon socket).

Still open: D3 (lean on the driver's `bounded` mode and capability manifest), D4 (lighter process,
relaxed Go pin) and D5 (local agent loop behind a dev flag).

### Findings from piloting the real driver (2026-12-03)

- **Observation works end to end** through the branch's code with 0.73.0. The screenshot is 840×504 @2x,
  `frame_valid: true`, with a 9-element accessibility tree.
- **Cua sessions are tied to the connection.** Element tokens and snapshots belong to a session on one MCP
  connection, and they disappear when the connection closes. The branch's exchange closes after any failure and
  allows only one tool, so the broker must keep **one long-lived driver connection per desktop
  session** and route observe and act through it. This changes step 2.
- **Driver reports aren't proof.** An AX-press click came back as `effect: unverifiable`, yet the target's own
  state showed it worked. `type_text` came back as `confirmed`, with the note that the field commits only at end of edit.
  This backs the spec's split between "delivered" and "independently verified".
- **The remote path works through a relayed socket.** A long-running daemon on a stable socket, reached through a relay that
  stands in for `ssh -L`, served observe, click and type. Because the daemon must run in the controlled Mac's GUI session, its
  first start happens from that Mac's own Terminal.
- The decoder labels a full observation `partial` (likely `elements_complete: false` / `degraded: null`).
  That needs a look in step 2.

### Agent-driven computer use (2026-12-03, later)

A `computer` tool (`CERCANO_COMPUTER_USE=1`, optional `CERCANO_COMPUTER_USE_APPS=App1,App2` allowlist)
gives Cercano's agent loop practical computer use with the pinned driver. The user's simple PilotTarget test passed.
A complex test (Calculator computation → TextEdit → plain text → Save sheet with ⌘⇧G → close; run with GLM-5.3) showed:

- **Good:** the agent recovered from Calculator starting in Programmer mode (picker didn't open, so it used ⌘1), entered the
  calculation, opened TextEdit, created and typed into a document, and reached the Save sheet. It adapted to refusals.
- **Blocker – screen capture stalls.** Mid-session, every capture began taking 30–60 s or failing
  (`tool_invocation_failed`), for every app, while permission checks still said "granted". Likely a macOS screen-recording
  re-confirmation prompt, or a grant change that needs the terminal relaunched. A *degraded capture* signal and a hard timeout
  that tells the model "capture unavailable" are needed, instead of minute-long hangs.
- **Dialogs/sheets:** the driver refused ⌘⇧G sent to the Save sheet window. The agent did not finish the save before the run was
  stopped. Sheets need first-class handling (target the sheet's owner window, or `invoke_menu` / set the filename field via AX).
- **CLI bug (strict mode):** parallel tool calls produce simultaneous approval prompts that the TUI renders on top of each other,
  and keypresses go to the input queue instead of the prompt.
- **Existing bug:** `cercano -mcp` in degraded mode (store owned elsewhere) panics on any tool call (nil agent client).

### Fuller action set (2026-12-03, evening)

The `computer` tool now covers the useful part of the 0.73.0 driver through one Cercano-neutral catalogue
(`source/computeruse/desktop/actions.go`). Each action has a tier, and the tool's approval tier comes from that tier.

| Tier | Actions |
|---|---|
| R (silent) | list_apps, list_windows, screenshot, zoom, read_page, verify, desktop_screenshot, screen_size, cursor_position, status, list_displays |
| W | click (button/count/modifiers), double_click, right_click, type, key, scroll, drag, set_value, select_menu, **bring_to_front**, set_window_frame, move_cursor, launch_app (+urls), clipboard_write, clipboard_read, create_display, remove_display |
| X | kill_app (the driver only kills apps it launched itself) |

- With `CERCANO_COMPUTER_USE_APPS`, desktop_screenshot, move_cursor and clipboard_read are refused, because they reach beyond the allowed apps.
  Every pid-targeted action is checked against the allowlist before the driver is involved.
- Every driver call is time-bounded (20 s for captures, 30 s otherwise). A stall now returns a refusal that says
  "capture unavailable" instead of hanging for a minute.
- The live test (`CERCANO_CU_LIVE=1`) proves the following against PilotTarget's own state file:
  - click, type and set_value change the target as intended;
  - verify passes for set_value and for the window bounds;
  - set_window_frame, select_menu (Actions › Reset) and the ⌘R shortcut work;
  - bring_to_front and zoom work, and the read-only actions succeed;
  - kill_app of a process the driver did not launch is refused.
- Driver tools **not exposed**, and why:
  - `browser_*`: attaches to the user's real browser profile, so it needs its own target-binding design.
  - `run_script` / `run_steps`: they execute inside the driver, beyond per-action approval and the allowlist.
  - `parse_visual_regions`: needs the optional `cua-perception` extension, which isn't installed and whose licensing is unverified.
  - Admin and cosmetic tools: config, updates, extensions, recording, cursor theming, sessions.

### Agent feedback round (2026-12-03, night)

- **"Background key events aren't landing."** I couldn't reproduce this. In background mode, with another app in
  front, keys reached a native text field (with and without an element target) and Calculator (`7` showed in its display).
  But the driver labels **every** key and chord `effect: unverifiable`, including the ones that worked, and agents read that as failure.
  The tool now says "delivered; cannot confirm, check before retrying", so the agent doesn't resend and double the input.
  `foreground:true` is still the fallback for surfaces that really drop background keys (Electron and other web content).
- **"Tree truncated by node budget."** Screenshots now walk up to 800 rows by default (the driver's default is 250; we used 400).
  The agent can pass `query` (`'Save|Name'`), `max_elements` (up to 3000) and `tree_only`, and a cut-off tree comes with a hint saying how to narrow it.

### Advanced test (expense files → Calculator → TextEdit report → Save dialog → Finder → window halves)

The run **passed**. Agent notes, triaged:

| Note | Cause | Now |
|---|---|---|
| Calculator ignored the keyed sum | **Ours:** a multi-item `keys` list was sent as one chord. Pressed one at a time in background, Calculator takes `1 . 5 + 2 =` (verified) | `key` is an ordered sequence; items may be chords (`cmd+s`); old `['cmd','s']` still a chord; stops at the first refusal and says how many were sent |
| Clicked rows that turned out to be other elements | **Ours:** row numbers silently resolved against the newest screenshot | Optional `snapshot` guard refuses rows from a replaced snapshot; every screenshot names its snapshot |
| x/y confusion; out-of-range drop point silently reinterpreted | Unit docs missing; driver reinterprets out-of-range points | Points outside the latest screenshot are refused (with its pixel size); description says x/y are screenshot pixels everywhere except set_window_frame |
| Background drag never dropped | Driver | drag always runs foreground |
| set_window_frame "did not settle" until fronted | Driver | auto bring_to_front + one retry |
| Save-dialog path doubled with type; text-area set_value didn't mark doc edited | Driver/AppKit end-of-edit semantics | Guidance: set_value for dialog fields; nudge (space, delete) after set_value in documents |
| verify role "text area" → unknown | Selector needs AX role names | Guidance lists AXTextArea etc. |
| Path-bar press −25206; "Go › Enclosing Folder" ambiguous; disabled view-mode menu items | Driver / Finder | Open; workarounds (⌘↑, toolbar) were found by the agent |

The capture stall happened again once during the live test (20 s timeout, then refused). The retry passed. Both times another driver
(Cua Spaces' copy, plus the running agent's driver) was active. This points to the multi-driver contention item: one shared driver per desktop.

### Change reports and one driver per machine (2026-12-03, late; built without touching the desktop)

- **Change report after input.** After click, type, key, scroll, set_value, drag or select_menu on a window the agent has
  a screenshot of, the tool re-reads that window as a diff (`since:<snapshot>`, tree only, same query and size as the
  screenshot) and appends "(after: …)": the changed rows, or "no change", which means the input probably didn't land.
  Row validity follows the diff:
  - unlisted rows keep their numbers;
  - after a `reindexed:` line, or a fallback to a full read, old rows are refused and the agent is asked for a screenshot.

  `no_readback:true` turns the report off.
- **One shared driver per user.**
  - The daemon lives at `~/.config/cercano/computer-use/cua.sock`. It is started under a file lock, each agent host joins
    with its own MCP proxy, and a version or driver-path change restarts it.
  - A `/bin/sh` keeper is the daemon's parent (`--parent-liveness-stdio`). It stops the daemon once no registered host is alive,
    even after crashes.
  - `CERCANO_CU_PRIVATE_DRIVER=1` keeps the old private daemon per host.
- **Control lease.** Only one conversation, machine-wide, may change the desktop; looking is free.
  - The lease renews on every action and lapses after 120 s idle (`CERCANO_COMPUTER_USE_LEASE_SECONDS`), or at once if its host is gone.
  - A new `release` action hands it over early.
  - Each conversation also gets its own driver session label and snapshot maps, so two conversations can't invalidate each other's rows.
- Tested with unit tests only, including a fake daemon (the test binary) covering start, reuse, version restart,
  last-out stop and keeper cleanup without Close. **Still to validate on the real desktop:** the driver's actual diff
  format and `since_status` values, TCC attribution through the keeper, and two agents contending for the lease.

## 5. Plan: thin slices, each ending in a demo

Each step: implement → tests → **pilot demo you can run** → short status update.

| Step | Goal | Demo you can run | Maps to plan phases |
|---|---|---|---|
| **0** ✅ | Pilot environment | `doctor`, `observe` against the target | — |
| **1** ✅ | Real observation with the pinned driver | `observe` writes a real `screenshot.png` and `tree.md`. Driver 0.73.0 pinned. Remote path simulated. | 4 |
| **1b** | Two-machine run | `pilot.sh deploy` / `remote` against your second Mac | — |
| **2** | First real action through product code | Make the driver exchange long-lived per session, then add `click` from the pilot: one execute path (click builder → exchange allowlist adds `click` → `DecodeActionReport`). Success means `state` shows `presses: 1`. Then `type` (text appears in `state`). The outcome distinguishes "driver reported" from "independently verified". | 4 |
| **3** | Runnable broker | A `computeruse broker` executable serving gRPC on a local socket. It owns the Cua daemon, composes `Core` + `cuabridge` + backend, has no auth for now (D2), and adds action RPCs to the dev proto. The pilot switches to talking gRPC. Demo: two pilot clients at once, lease contention, first client exits and the second keeps working. | 2, 3, 5 |
| **4** | Approval and visible control | A per-action approval prompt in the pilot, an on-screen indicator (Cua agent cursor) and a working **stop**. Revoking a grant mid-sequence refuses the next action. | 3, 5 |
| **5** | CLI integration | `cercano-cli` discovers and launches the broker, onboards permissions and shows control status. A `/computer` command runs observe, click and type locally. | 5 |
| **6** | App identity spike | A minimal signed `.app` wrapping the broker, so macOS grants belong to Cercano. Check that grants survive rebuilds and upgrades. This is the riskiest platform question, so we take it before packaging. | 4, 6 |
| **7** | Agent loop (if D5 approved) | The model sees screenshots and proposes actions; the user approves each one. Local machine only. | (new) |
| **8** | Hardening to release | mTLS and Keychain (fix the .NET TLS crash), retention and restart recovery, adversarial security review, packaging (Homebrew), install, upgrade and uninstall. | 3, 6, 7 |
| **9** | Conversation routing | Integrate with the execution-location effort (selected-machine routing, vision destination). | 8, 9 |
| later | Windows, Avalonia/.NET consumer acceptance | | 4, 7 |

Next: 1b (your second Mac) and step 2.

## Standard-tool gaps closed (2026-12-04)

Compared against the usual computer-tool action set and the driver's own tool list (`cua-driver list-tools` / `describe`, static, no desktop):

- **wait** `{duration_ms ≤ 10000}`: tier R, host-side sleep. On an observed window the change report shows what changed meanwhile (without the "input did not land" hint).
- **scroll `by: line|page`**: passed through.
- **Role/label targeting** `{role?, label?, nth?, timeout_ms?}` for click, double_click, right_click, type, scroll, set_value. Only the driver's `run_steps` resolves names, so the host builds one step itself, pinned to the already-checked pid and window_id (never `app`/`window` names, which would bypass the allowlist). A failed step (no match, several matches) is a refusal. `key` refuses role/label (keys go to the focused element).
- **`ax_action`** on click (element or role/label only): press, show_menu, pick, confirm, cancel, open, show_alternate_ui (hover-only controls), show_default_ui.

Still not offered: hold_key / mouse down-up (the driver has no primitive), model-written run_steps batches, browser_* tools, from_zoom clicks.

Needs live validation: run_steps' real per-step report shape (`stepFailed` reads `ok` and `steps[].status` defensively); whether run_steps' own fresh read disturbs our diff readback; the role names the driver accepts (`button` vs `AXButton`). Live test now clicks by role/label and waits.

### Feature-test follow-up (2026-12-04)

Read from the conversation DB (full tool results). Role/label failures surface correctly (`run_steps: step 1 of 1 failed … ERROR (find|action)`); short role names (button, popupbutton, radiobutton, textfield) work. The -25205 was a Save pressed under the Replace alert (no effect); now reported as "uncertain" with a change report. Role/label actions on a window with no earlier read now ask run_steps to `observe`, adopt its snapshot, and skip our own readback. Upstream driver bug: hotkey cmd+s resolves to menu "Save" and misses "Save…". Needs live check: the observe reply shape (snapshot id found by regex, last match).

## Driver 0.86.0 (2026-12-25)

Pin moved from 0.73.0 to 0.86.0 (same signer, team YCK386LBJ7; sha256 in the lock file). Static check: every argument Cercano sends exists in 0.86's schemas (`describe`), no desktop access.

- Removed driver tools mapped onto replacements: double_click → `click count:2`, right_click → `click button:right`, hotkey → `press_key` + `modifiers`, move_cursor → `click button:none scope:desktop`, get_screen_size / get_cursor_position → `get_desktop_state metadata_only:display|pointer`.
- `zoom` is now host-side: a full-resolution `get_window_state` (`display_only`, no tree) cropped around the region plus 20% padding, JPEG. Needs a screenshot first (corners are screenshot pixels).
- `read_page` dropped: `page` is gone; browser reading needs the browser_* design.
- `set_value` no longer takes `delivery_mode`.

Agent feedback on window layout (Chrome/Preview session):
- `set_window_frame` now reads the window's real frame back from `list_windows` and reports it next to the request. A frame that arrived after the driver stopped waiting is a success; one that landed elsewhere is a refusal that explains display edges, menu bar and Dock.
- `bring_to_front` "not verified as frontmost" is no longer a refusal: the app is activated; the note says why the exact window could not be proven first.
- `list_windows` is rendered compactly: exact titles (tells the model to match them exactly) and frames; capture indicators and passive popups dropped; untitled helper windows summarised per app.

Needs live validation: everything above against the real 0.86 driver (live test, blindfold challenge), the `list_windows` record shape (`windowRecords` searches for the first array of objects with `window_id`), and TCC attribution after the daemon restart.
