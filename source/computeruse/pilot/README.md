# Computer-use pilot environment

A place to try the branch's computer-use code against **the same pinned Cua driver
Cercano will ship**, on this Mac or on a second one. **Development only.** There's no
auth, and `cupilot` enforces none of the broker's authorization model.

## Pieces

| Piece | What it is |
|---|---|
| `release/cua/cua-driver.lock.json` | The driver dependency: `cua-driver-rs` version, release asset URL and SHA-256. The asset is the bare universal binary that a host app embeds, without Cua's own `CuaDriver.app`. |
| `pilot.sh` | Entry point. Builds universal binaries, fetches the driver and verifies its SHA-256 and code signature, then installs everything under `~/.cercano-pilot` (override with `CUPILOT_HOME`). |
| `cmd/cupilot` | Go harness. By default each run starts a private `cua-driver serve --embedded` daemon and stops it afterwards. With `-socket`, it attaches to an existing daemon. |
| `target/PilotTarget.swift` | Disposable window ("Press me" button and a text field). It writes its own state to `~/.cercano-pilot/target-state.json`, so we can check an action's real effect instead of trusting the driver. |

Commands are split into two kinds:

- **Product path**, which goes through the branch's code (`backend/cua`, `backend/cua/mcpstdio`): `observe`.
- **Dev path**, a raw MCP client for Cua tools the branch doesn't wrap yet: `tools`, `windows`, `call`.

## On this Mac

```sh
cd source/computeruse
pilot/pilot.sh build            # universal cupilot + PilotTarget, fetch + verify the pinned driver
pilot/pilot.sh doctor           # driver version, permissions, screen
pilot/pilot.sh target start     # prints pid and window_id
pilot/pilot.sh observe <pid> <window_id>   # -> ~/.cercano-pilot/out/{screenshot.png,tree.md,observation.json}
pilot/pilot.sh state
pilot/pilot.sh target stop
```

Acting (dev path for now). Snapshots and element tokens belong to the **session on one
connection**, so read and act inside one `shell`, using the same `session` label:

```text
pilot/pilot.sh shell
cupilot> call get_window_state {"pid":P,"window_id":W,"session":"p","include_screenshot":false}
         ... snapshot_id=s0000000N, rows [1] "Press me", [2] text field
cupilot> call click {"pid":P,"window_id":W,"session":"p","element_token":"s0000000N:1"}
cupilot> call type_text {"pid":P,"window_id":W,"session":"p","element_token":"s0000000N:2","text":"hi"}
cupilot> exit
pilot/pilot.sh state      # presses / text changed?
```

## Driving a second Mac

The setup is the same. The daemon runs **on the Mac being controlled**, and the client
talks to it through an SSH-forwarded Unix socket. Nothing listens on the network except sshd.

```sh
# on this Mac: build and copy everything (including the pinned driver) over SSH
pilot/pilot.sh deploy other-mac

# on the other Mac, in Terminal ON ITS SCREEN (directly or via Screen Sharing):
~/.cercano-pilot/pilot.sh doctor          # first time: grant Terminal Accessibility + Screen Recording there
~/.cercano-pilot/pilot.sh target start    # optional disposable target, prints pid/window_id
~/.cercano-pilot/pilot.sh daemon          # leave running

# back on this Mac:
pilot/pilot.sh remote other-mac            # shell against the other Mac's desktop
pilot/pilot.sh remote other-mac doctor     # or any single command
```

Requirements: Remote Login enabled on the other Mac, and key-based SSH as the **same user
who is logged in at its screen**.

Why the daemon has to start from the other Mac's own Terminal: macOS ties screen capture
and input to the logged-in GUI session and to the privacy grants of the app that launched the
process. A daemon started from a plain SSH login runs outside that session, under `sshd`, and
gets neither. Making a remotely started daemon land in the GUI session with its own grants is
the same problem as the product's signed-app identity (plan step 6).

The local simulation (daemon on a stable socket with a relay in front, standing in for `ssh -L`)
was verified: observe, click and type all worked through the relay. A real two-machine run hasn't been done yet.

## Permissions

`doctor` prints `accessibility` and `screen_recording` as seen **by the daemon**
(with `-socket` or `remote`, that's the remote machine). Without them, `observe` returns
`partial` with no image or tree. That's an honest result, not a crash.
