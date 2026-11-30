# Opt-in installed21 Calendar events fixture

This is a Darwin/arm64 offline package fixture. It does not change the package defaults, the historical fixtures, or the supported-tool policy. Run from the checkout root with the accepted local installed20 artifacts present and the pinned commits available in the local Git object database. Use the pre-existing local Go module cache; a missing module is a failure, not a reason to fetch it. No shared source preparation is used.

```sh
/opt/homebrew/bin/python3.13 -I -B verification/google-workspace-package/twenty_one_bundle.py
# Set run to the fresh scratch/installed21-* directory printed above.
/opt/homebrew/bin/python3.13 -I -B -m unittest discover \
  -s verification/google-workspace-package -p 'test_*.py' -v
/opt/homebrew/bin/python3.13 -I -B verification/google-workspace-package/twenty_one_host.py "$run/installed21.json"
/opt/homebrew/bin/python3.13 -I -B verification/google-workspace-package/twenty_one_host.py "$run/installed21.json" --race
```

Run the host commands serially. Each runs `shell` then `direct`, with separate full-grant and missing-grant cases. Do not reuse generated overlays or a previous installed21 bundle as assembly inputs.

## Anchors

- Calendar source: `f92d5f5af871cfa985d5099e02c689b8e929b936`; host: `c4765724e5b0cce39aeb5804f271cbf40f71a36c`.
- Read-only installed20 baseline: `scratch/google-package-real-bundle-sourcec52dea4a5b3f-v93xqe9w` (source `c52dea4a5b3f6c08fc69d1e64e529fe574b66078`). Evidence SHA-256 `6de685fb3d1c40fbcbc3933a03da4bcd7f5affcce2d29f053caf399027882885`; manifest SHA-256 `f3e59082a81f486b2e7fd946ef086837b7b963ed5ad4cebf475f34b6cc746fa3`. The evidence is discovery-only; its anchored inventory is the assembly input, not proof of installed21 behavior.
- Accepted local `runtime.tar` SHA-256 `095aeec79eebfa01abb9066fc65b98c1dae9cc4c5f31a48cbed1860ca0f0d83d`; `dependencies.tar` SHA-256 `abc40c8df5128740a1f5a25e411df5e7d846a90c6e906061ae0f9c5fb573a8b7` (bundled CPython 3.13.9 and 89 lock-derived wheels).
- Calendar patch Git blob `2c23d2a67017d80e74b200baa7949f4efa047810`, SHA-256 `df47c4701375f2f896e7577da0f69df4b74c1900cee00526d7968079d175d7d9`; applied with `--fuzz=0` and no offsets. Exact inventory delta: add `policy_calendar_events.py`; change only the manifest, bundle policy, `upstream_strict.py`, `workspace_app.py`, and `core/utils.py`. The installed21 source tar SHA-256 is `ec6677c07e8407fc6b5b75f5ca822049dec53750de4c7c462df841cc3a08b0d6`; manifest SHA-256 is `469a01359fff43cae7945194f559bfbd2f26eaff80ce9e15917d163d17c44fc6`.
- The host runner renders hash-pinned installed17 templates through the existing installed20 helpers, with helper bytes checked against `388e407e2785ca3d64953da2ca3723e08238e417`. The wire case and exact expected text are read from the pinned host acceptance test, with only its rendered email adapted to the installed harness identity.

## Checks and recorded run

The fresh mode-0700 work directory was `scratch/installed21-4mjh9t9o`. Assembly evidence is `installed21.json` in that directory and the install is `relocated/bundle`. Package unit checks passed **54/54** (`unit.log`; host Python 3.13.13). Go 1.26.3 on Darwin/arm64 passed all four mode executions, with both subtests passing in each:

| Run | Work directory under `scratch/installed21-4mjh9t9o` | Results |
| --- | --- | --- |
| Normal | `normal-nb91mmww` | `shell.log` and `direct.log` PASS; preflight evidence in `controls-dq_c9d0u/` |
| Race | `race-_zlzvwpz` | `shell.log` and `direct.log` PASS; preflight evidence in `controls-fn_ygpwt/` |

- **Catalog:** The relocated bundle's real `launch` returned exactly the installed20 names plus `get_events`, with no duplicates, cursor, or admitted tool dispatch. The qualified policy delta is exactly `gcalendar.calendar_tools.get_events`.
- **Dispatch:** Bundled `runtime/bin/python3.13 -I -S -B` ran the generated `calendar_payload.py`, which invokes installed `entry.py` and substitutes the final `httplib2` HTTPS connection. The synthetic bodyless GET had origin `https://www.googleapis.com`, path `/calendar/v3/calendars/offline-calendar%40example.invalid/events`, and exactly `timeMin=2030-05-06T00:00:00Z`, `timeMax=2030-05-07T00:00:00Z`, `maxResults=2`, `singleEvents=true`, `orderBy=startTime`, `alt=json`, with no `pageToken`. The oracle checked the synthetic admitted subject, email, client ID, bearer, and literal scope. It counted sends before validating them. The Tasks barriers reported `barrier` and `barrier,events,barrier`, demonstrating one Calendar send and no retry, second page or link fetch in the exercised call. Both links and `offline-next_2=` remained data in the exact rendered response.
- **Scope:** The negative configuration retained Calendar write scope but omitted literal `https://www.googleapis.com/auth/calendar.readonly`. MCP initialization was rejected in both modes; no narrowed policy or per-tool denial was substituted.
- **Controls and cleanup:** Both preflights accepted only the exact descriptor handoff and rejected all five malformed handoffs before target execution. The per-target journals (`shell-{true,false}`, `direct-{true,false}`) record pre-target and final descriptor gates, credential/write/TCP/UDP and endpoint denials, and the anonymous socketpair and inherited-listener positive controls. The tests reaped the owner, drained the generation and fenced late calls. Installed inventory was unchanged and the harness left no private authority roots. Authority roots used the canonical per-user temporary directory so production ACL checks remained in effect. Private scratch logs and artifacts are retained as evidence.

This does not establish real OAuth, live Google HTTPS, automatic pagination, or release/activation/distribution approval. The shell result is catalog-only; the dispatch result is synthetic and uses a different launch path. The Go race detector checks the host test path, not the bundled Python process.
