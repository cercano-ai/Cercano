# Computer-use pilot environment

A place to try the branch's computer-use code against a real Cua driver on your
own Mac, one slice at a time. **Development only.** `cupilot` is not the broker
and enforces none of its authorization model.

## Pieces

| Piece | What it is |
|---|---|
| `pilot.sh` | Entry point. Builds everything into `~/.cercano-pilot/bin` (override with `CUPILOT_HOME`). |
| `cmd/cupilot` | Go harness. Starts a private `cua-driver serve --embedded` daemon in a fresh `/tmp/cupilot-*` dir and stops it on exit. |
| `target/PilotTarget.swift` | Disposable window ("Press me" button + text field). Writes its own state to `~/.cercano-pilot/target-state.json` after every change, so we can check an action's real effect instead of trusting the driver's report. |

Commands are split into two kinds:

- **Product path**, which goes through the branch's code (`backend/cua`, `backend/cua/mcpstdio`): `observe`. As each slice lands (click, type, broker over gRPC), it gets a product-path command here.
- **Dev path**, a raw MCP client for exploring Cua tools that the branch doesn't wrap yet: `tools`, `windows`, `call`. Its results tell us about Cua, not about our code.

## Quick start

```sh
cd source/computeruse
pilot/pilot.sh build
pilot/pilot.sh doctor            # driver, version, permissions, which app the grants belong to
pilot/pilot.sh target start      # opens "Cercano Pilot Target", prints its pid
pilot/pilot.sh windows <pid>     # find the on-screen window_id (it equals "window_number" in state)
pilot/pilot.sh observe <pid> <window_id>   # -> ~/.cercano-pilot/out/{screenshot.png,tree.md,observation.json}
pilot/pilot.sh state             # target's self-reported state
pilot/pilot.sh shell             # one daemon, many commands (needed when element tokens must persist)
pilot/pilot.sh target stop
```

Dev-path exploration of actions that aren't built yet, aimed only at the target window:

```sh
pilot/pilot.sh shell
cupilot> call get_window_state {"pid":<pid>,"window_id":<wid>}
cupilot> call click {"pid":<pid>,"window_id":<wid>,"x":60,"y":70}
cupilot> exit
pilot/pilot.sh state   # did "presses" go up?
```

## Permissions

Without macOS grants, `observe` returns `partial` with `degraded: true` and no image.
That's expected, and it's an honest result. `doctor` prints
`source.responsible_bundle_id`, which is the app macOS charges the grants to:

- A driver inside an `.app` bundle (for example the copy shipped in `Cua Spaces.app`) answers for **that app**.
- A bare `cua-driver` binary (`-driver /path` or `$CUA_DRIVER`) answers for **the terminal** that launched cupilot.

Grant **Accessibility** and **Screen Recording** to whichever app that is, under
System Settings → Privacy & Security. The shipped product will need its own
signed app identity; see the plan's decision D1.

## Driver selection

Search order: `-driver` / `$CUA_DRIVER`, then `/Applications/CuaDriver.app/...`, then
`/Applications/Cua Spaces.app/Contents/Helpers/cua-driver`, then `cua-driver` on `PATH`.
The telemetry and update-check opt-outs are always set.
