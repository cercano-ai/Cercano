# Narrow upstream opt-out source evidence

Fetched 2026-11-29 from trycua/cua pinned commit `80687f6acf4be10997f1d80cd7db1cb974775d9d`. Only the two linked source files were fetched; retained excerpts below are source evidence, not a driver runtime test.

## [telemetry.rs](https://raw.githubusercontent.com/trycua/cua/80687f6acf4be10997f1d80cd7db1cb974775d9d/libs/cua-driver/rust/crates/cua-driver/src/telemetry.rs)

Lines 47–49:
```rust
pub const ENV_TELEMETRY_ENABLED: &str = "CUA_DRIVER_RS_TELEMETRY_ENABLED";
const ENV_TELEMETRY_ENABLED_COMPAT: &str = "CUA_TELEMETRY_ENABLED";
const ENV_TELEMETRY_DEBUG: &str = "CUA_DRIVER_RS_TELEMETRY_DEBUG";
```

Lines 219–245:
```rust
fn effective_enabled() -> (bool, &'static str) {
    // The cross-tool opt-out wins over everything.
    if crate::env_vars::var("DO_NOT_TRACK").is_some_and(|v| {
        let v = v.trim();
        !v.is_empty() && v != "0" && !v.eq_ignore_ascii_case("false")
    }) {
        return (false, "do_not_track");
    }
    if let Some(value) = parse_env_bool(ENV_TELEMETRY_ENABLED) {
        return (value, "environment");
    }
    if let Some(value) = parse_env_bool(ENV_TELEMETRY_ENABLED_COMPAT) {
        return (value, "environment_compat");
    }
    // The switches every Cua program shares: `CUA_TELEMETRY`, then
    // `cua config set telemetry off` / the Spaces app setting.
    if let Some(value) = parse_env_bool(cua_telemetry::config::ENV_TELEMETRY) {
        return (value, "environment_shared");
    }
    if shared_config_disabled() {
        return (false, "shared_config");
    }
    if let Some(value) = persisted_enabled() {
        return (value, "persisted");
    }
    (true, "default")
}
```

Lines 2541–2548:
```rust
fn parse_env_bool(name: &str) -> Option<bool> {
    let value = crate::env_vars::var(name)?;
    match value.trim().to_ascii_lowercase().as_str() {
        "0" | "false" | "no" | "off" => Some(false),
        "1" | "true" | "yes" | "on" => Some(true),
        _ => None,
    }
}
```

## [version_check.rs](https://raw.githubusercontent.com/trycua/cua/80687f6acf4be10997f1d80cd7db1cb974775d9d/libs/cua-driver/rust/crates/cua-driver/src/version_check.rs)

Lines 54–57:
```rust
/// Single-invocation opt-out env var. Recognised values mirror the
/// telemetry opt-out: `0|false|no|off` disables the check, everything
/// else (including unset) leaves it on.
const ENV_UPDATE_CHECK: &str = "CUA_DRIVER_RS_UPDATE_CHECK";
```

Lines 84–104:
```rust
/// No-op when:
/// - `CUA_DRIVER_RS_UPDATE_CHECK` env var is set to a falsy value
/// - The persisted config flag `update_check_enabled` is `false`
/// - `CARGO_PKG_VERSION` has a pre-release suffix (source / dev build —
///   nothing on GitHub will be "newer" in a meaningful way)
pub fn maybe_announce_update() {
    if !is_enabled() {
        tracing::debug!(target: "cua_driver::version_check",
                        "update check skipped (opt-out / pre-release build)");
        return;
    }

    let current = env!("CARGO_PKG_VERSION").to_owned();

    let task = move || {
        run_check_and_announce(
            &current,
            || fetch_latest_version().map_err(|e| e.to_string()),
            std::io::stderr(),
            true,
        );
```

Lines 549–563:
```rust
fn is_enabled() -> bool {
    if let Some(false) = parse_env_bool(ENV_UPDATE_CHECK) {
        return false;
    }
    if let Some(false) = read_config_flag() {
        return false;
    }
    if is_prerelease(env!("CARGO_PKG_VERSION"))
        && crate::release_channel::ReleaseChannel::from_version(env!("CARGO_PKG_VERSION"))
            != Some(crate::release_channel::ReleaseChannel::Nightly)
    {
        return false;
    }
    true
}
```

Lines 579–586:
```rust
fn parse_env_bool(var: &str) -> Option<bool> {
    let raw = crate::env_vars::var(var)?;
    match raw.trim().to_ascii_lowercase().as_str() {
        "0" | "false" | "no" | "off" => Some(false),
        "1" | "true" | "yes" | "on" => Some(true),
        _ => None,
    }
}
```

## Interpretation and boundaries

`DO_NOT_TRACK=1` satisfies the trimmed, nonempty, not-0/not-false guard and
returns disabled before the driver override, compatibility override
`CUA_TELEMETRY_ENABLED`, shared `CUA_TELEMETRY`, shared config or persisted
preference. Thus compatibility/shared telemetry true cannot override this guard
in this pinned source. Both parsers recognize `false`; update `is_enabled`
returns false before reading config, and `maybe_announce_update` returns before
creating the background task when disabled.

This supports the exact launch assignments, not complete startup-path, runtime,
or proxy-service control proof. An already running service's environment is
unaffected. Explicit update commands and network-wide disable are not established.
Correspondence between this source and any installed artifact remains unresolved.
No driver, native endpoint, or update/telemetry runtime was exercised.
