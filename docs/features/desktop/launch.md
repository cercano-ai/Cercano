# Launch Cercano Desktop on macOS

This internal beta runs from a **trusted source checkout**. It is not a signed desktop installer. The `cercano_d` command opens a new instance of the app. It does not replace the `cercano` terminal command. For help after launch, see the [desktop user guide](README.md).

## Prepare a Mac

Run the commands below from the repository root. Use the .NET 10 SDK (including the runtime), Go at the version required by [the server module](../../../source/server/go.mod), Python 3.9 or later, and Apple Command Line Tools. Check the tools before you build:

```sh
dotnet --list-sdks
go version
python3 --version
xcrun --find clang
```

The local build targets the Mac's architecture (`arm64` or `x86_64`). It needs the .NET runtime on the machine where it runs. The build includes an agent discovery helper, **not the agent itself**.

Prepare an agent before you start:

- **Testing this branch:** Use the [development host instructions](../../agent/development-generations.md). To publish a host from this checkout, run the following in a separate terminal. It also opens the terminal client. Leave the host running. If you use `XDG_CONFIG_HOME`, the launchers can default to different directories. Set `CERCANO_DEVELOPMENT_STATE` to the same absolute directory in both terminals before starting either client.

  ```sh
  export CERCANO_REPO="$(pwd -P)"
  "$CERCANO_REPO/source/server/scripts/cercano-launcher.sh"
  ```

- **Using an installed agent:** Follow the [macOS installation guide](../../installation-macos.md) for the agent. The desktop helper uses a prepared installed session when available. If selection fails, it does not try another agent. Without prepared state, it can connect to or start a local agent. Installing the terminal client alone does not install the desktop app. An older agent may not support new desktop features.

## Generate the `cercano_d` command

[install-cercano-d.sh](../../../source/clients/desktop/install-cercano-d.sh) generates an executable launcher with the absolute path to this checkout. Choose an unused destination or one you intend to replace. The parent directory must exist. The generator replaces an existing file or symlink at that path, not the symlink's target.

```sh
mkdir -p "$HOME/.local/bin"
source/clients/desktop/install-cercano-d.sh --destination "$HOME/.local/bin/cercano_d"
export PATH="$HOME/.local/bin:$PATH"
command -v cercano_d
cercano_d
```

Check that `command -v` prints the path you chose. Add the `export PATH` line to your shell startup file if needed, or run `"$HOME/.local/bin/cercano_d"` directly. To try the app without installing a command, run [the repository launcher](../../../source/clients/desktop/cercano-d.sh) from the root:

```sh
source/clients/desktop/cercano-d.sh
```

The generator does not build the app. The launcher builds `source/clients/desktop/bin/Cercano.app` if the bundle is missing, then uses `open -n` to start it. A successful `open` does not confirm an agent connection. Check the connection in the window before you send a prompt.

## Select a target

| Command | Behavior |
| --- | --- |
| `cercano_d` | Prefer the published development host if its target file exists. Otherwise use local agent discovery. |
| `cercano_d --daylight` | Use the same target rule with the light appearance. |
| `cercano_d --dev-host` | Require the current published development target. |
| `cercano_d --dev-host=/absolute/path/to/selection.json --observe` | View a specific conversation. Supply an actual conversation selection file, not `current-target.json`. |
| `cercano_d --session /absolute/path/to/session` | Use an existing installed session file. |
| `cercano_d --address 127.0.0.1:50052` | Request a specific local endpoint. Substitute your agent's port. |

Use only one target selector. The launcher adds `--dev-host` automatically **only** for no arguments or `--daylight` alone. With other arguments, specify the target yourself. For read-only access, use an explicit selection file as shown above. The desktop rejects `--dev-host --observe` without a selection file. Older builds can silently ignore `--observe` in this form and start without viewer mode. Do not share session files or tokens.

The launcher checks for `current-target.json` in `$CERCANO_DEVELOPMENT_STATE` if set, otherwise in `${XDG_CONFIG_HOME:-$HOME/.config}/cercano`. The file selects the **agent**, independently of the checkout used for the **app**. If it is stale, check the state directory and publish a fresh host. Do not assume that a failed connection will switch to another agent.

## Update or repair the launch

- **Old app after a pull:** The launcher reuses an existing bundle. Run [build-mac-app.sh](../../../source/clients/desktop/build-mac-app.sh), then launch again. The explicit build also shows build errors in the terminal.

  ```sh
  source/clients/desktop/build-mac-app.sh && cercano_d
  ```

- **Moved checkout, wrong branch directory, or changed launcher script:** Run the generator again from the intended checkout. Changing `CERCANO_REPO` does not redirect an installed `cercano_d`. For parallel checkouts, use different destination names.
- **Window opens but cannot connect:** Check that the intended agent is running, that the target or session is current, and that the app can access its credentials. Rebuilding the app alone does not publish a development agent.
- **Remove the shortcut:** Remove only the generated file at the destination you chose. This does not delete conversations or uninstall the agent.
