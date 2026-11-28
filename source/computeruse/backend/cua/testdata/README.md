# Non-sensitive driver metadata fixtures

Captured on 2026-11-27, macOS darwin/arm64, from the installed executable
`/Users/bryancostanich/.local/bin/cua-driver`, required version **0.59.1**.

- `cua-driver.version.txt`: exact stdout of `cua-driver --version`.
- `get_window_state.describe.txt`: exact stdout of `cua-driver describe get_window_state`.

Both commands exited 0 with empty stderr. Initial metadata queries used
RunCommand with a 15-second timeout. They were repeated with stdout redirected
verbatim to these files, also with a 15-second timeout. Every invocation set:

```
DO_NOT_TRACK=1
CUA_DRIVER_RS_TELEMETRY_ENABLED=false
CUA_DRIVER_RS_UPDATE_CHECK=false
```

Only version/describe metadata commands were invoked. No call, serve, MCP,
native observation, desktop action, or response capture was performed. These
files contain public tool descriptions and JSON input schema, not screen data,
accessibility content, credentials, request results or a response schema.

The source input schema supports request construction tests only. It does not
prove runtime behavior, response shape, authentication, permission enforcement,
telemetry suppression in other launch paths, or platform acceptance. Tests read
these fixtures offline and never invoke the driver.
