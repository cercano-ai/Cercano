# Installed close fixture: isolated combined verification

The earlier suite at `/tmp/cercano-lci.2t0foo/logs` was on `e02f4e3933c3c665466d6a19f86422d62244b4ba`, not the combined revision below. In the same harness, `diagnostic.5iEjkU/denied-all.log` records all four ledger modes failing before the callback: the synthetic worker's Unix `bind` under `/private/tmp/cp-*` was denied (`operation not permitted`), and worker acquisition timed out after 10 seconds. `diagnostic.5iEjkU/allowed.log` records all four passing with a short socket root inside the unchanged allowlist. Those diagnostic runs are not the verification runs below.

`CERCANO_CLOSE_PROBE_WORKER_BASE` is a test-fixture override. Set it to an existing absolute private directory (use `0700`) whose resolved path is inside the harness's Unix-socket allowlist. The resolved base must leave five bytes for `/` and four hex digits within the existing 38-byte worker resource-root limit. The probe atomically reserves a private `0700` child per host and removes it on teardown; it does not reuse a worker directory or remove the supplied base. Unset or empty retains the short `/tmp/cp-*` default for ordinary runs. A turn error before the callback marker now surfaces at that wait; a successful turn return is not a readiness signal. The blocked callback entry barrier and existing deadlines are unchanged.

## Commands and results

Go `go1.26.3 darwin/arm64`. The disposable tree was `git archive` of `99cac90c99a00c5c4a9b1986c8d36c50c3345c73` with only `process_close_probe_test.go` overlaid from this checkpoint (SHA-256 `ecbdb9921fc7e4d5d27223c2e7dba24b6f54bc456849ab24fae616bcb95b851e`). Setup from the worktree (the recorded `mktemp` result was `combined.tVlVtz`):

```bash
root=/private/tmp/cercano-lci.2t0foo
run=$(/usr/bin/mktemp -d "$root/combined.XXXXXX")
mkdir "$run/tree"
git archive 99cac90c99a00c5c4a9b1986c8d36c50c3345c73 | tar -xf - -C "$run/tree"
file=source/server/internal/server/process_close_probe_test.go
cp "$file" "$run/tree/$file"
mkdir -m 700 "$root/v"
```

Run the following in Bash with the existing macOS harness and a populated module cache; dependency downloads are disabled. The two positive runs use separate temporary HOME, TMPDIR, and XDG directories and a shared Go build cache. `isolation.sb` is unchanged: restricted loopback, allowlisted Unix sockets, `/Users` denied except read-only module cache access, and credential service lookups denied. The route subtests use fixture-only in-memory secrets.

```bash
verify() (
  mode=$1; shift
  f="$run/$mode"
  mkdir -p "$f"/{home,tmp,cfg,data,cache,state,run}
  cd "$run/tree/source/server" || exit
  regex='^TestProcessCloseInstalledCallbacks$'
  probe_env=(CERCANO_CLOSE_PROBE_WORKER_BASE="$root/v")
  if [ "$mode" = denied ]; then
    regex='^TestProcessCloseInstalledCallbacks$/^ledger-read$'
    probe_env=()
  fi
  set -x
  /usr/bin/env -i PATH=/opt/homebrew/bin:/usr/bin:/bin:/usr/sbin:/sbin \
    HOME="$f/home" TMPDIR="$f/tmp" XDG_CONFIG_HOME="$f/cfg" XDG_DATA_HOME="$f/data" \
    XDG_CACHE_HOME="$f/cache" XDG_STATE_HOME="$f/state" XDG_RUNTIME_DIR="$f/run" \
    "${probe_env[@]}" CERCANO_DISABLE_CREDENTIALS=1 \
    GOENV=off GOWORK=off GOTOOLCHAIN=local GOPROXY=off GOSUMDB=off \
    GOMODCACHE=/Users/bryancostanich/go/pkg/mod GOCACHE="$root/build-cache" \
    /usr/bin/sandbox-exec -f "$root/isolation.sb" /opt/homebrew/bin/go test "$@" \
    -json ./internal/server -run "$regex" -count=1 -timeout=120s \
    > "$f/results.jsonl" 2> "$f/stderr"
)
(verify normal; echo $? > "$run/normal.exit") > "$run/normal.command" 2>&1 &
(verify race -race; echo $? > "$run/race.exit") > "$run/race.command" 2>&1 &
wait
# Expected exit 1: same sandbox, no socket-base override.
(verify denied; echo $? > "$run/denied.exit") > "$run/denied.command" 2>&1
```

| Run | Exit | Result |
|---|---:|---|
| Normal | 0 | All 15 installed callback cases passed, no skips (package 63.539s). |
| Race | 0 | All 15 installed callback cases passed, no skips or race reports (package 83.151s). |
| Denied control | 1 (expected) | `ledger-read` reported `RunTurn failed before callback marker` with the worker socket readiness error after the existing 10s worker timeout; host watchdog did not fire. |

Both positive runs included `ledger-read`, `ledger-invalid`, `ledger-read-unknown`, `ledger-invalid-unknown`, `dispatch-invalid`, and `dispatch-independent-unknown`. The supplied base was empty after both runs. Logs and command traces are under `/tmp/cercano-lci.2t0foo/combined.tVlVtz`.

These are focused subprocess checks, not full server/CLI suites or final-candidate gates. They use a synthetic worker peer, real host runner and installed callbacks, disposable SQLite, authenticated control transport, and replacement-host probes. They do not verify an installed terminal, live providers, crash recovery, or default-path success outside this sandbox. No live state or services were exercised.
