# Ordinary-close bridge: sandbox worker socket isolation

## Reproduction before the fix

Base: `20109254682a0b4e79b0838269b358aaaff99cce`. In `/tmp/lc.2hm0US/logs/`, both `journey.exit` and `journey-race.exit` are `1`. The corresponding `*.command` files record the explicit invocations with `CERCANO_CLOSE_PROBE_WORKER_BASE=/private/tmp/lc.2hm0US/w`. Both journeys timed out waiting for worker sockets under `/private/tmp/cdp-*`, outside the profile's `/private/tmp/lc.2hm0US` Unix-socket allowlist. The timeout alone does not show the bind error.

Before making any fixture edits, ran the archived normal bridge in its synthetic worker mode and an inside-allowlist bind control, under the original profile:

```bash
ulimit -c 0
r=/private/tmp/lc.2hm0US
outside=$(mktemp -d /private/tmp/cdp-bind.XXXXXX)
inside=$(mktemp -d "$r/w/b.XXXXXX")
trap 'rm -f "$outside/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.sock" "$inside/control.sock"; rmdir "$outside" "$inside"' EXIT
/usr/bin/env -i CERCANO_ORDINARY_CLOSE_MANIFEST="$inside/manifest" \
  /usr/bin/sandbox-exec -f "$r/isolation.sb" "$r/bin/bridge" worker \
  --socket "$outside/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.sock" > "$inside/worker.log" 2>&1
# Exit 2; worker.log contained the panic below.
cat "$inside/worker.log"
rm "$inside/worker.log"
/usr/bin/env -i /usr/bin/sandbox-exec -f "$r/isolation.sb" /usr/bin/ruby -rsocket \
  -e 'UNIXServer.open(ARGV.fetch(0)).close' "$inside/control.sock"
# Exit 0.
```

Worker output: `panic: listen unix /private/tmp/cdp-bind.khnoN8/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.sock: bind: operation not permitted`.

## Fixture-only change

The CLI journey forwards the existing `CERCANO_CLOSE_PROBE_WORKER_BASE` override explicitly into the otherwise curated bridge environment. The bridge resolves the supplied absolute private directory and checks the worker socket length budget. It atomically reserves a separate `0700` resource root for each host, then cleans up only those owned children after host teardown; the caller's base is not removed. With no override, the bridge still uses short private `/tmp/cdp-*` roots. Other users of the shared setup keep their default. No sandbox permission, timeout, production code, or disabled-credential attestation was changed.

## Isolated offline verification

Ran `/bin/bash /private/tmp/jc.CEv2nk/run.sh /private/tmp/jc.CEv2nk` with Go `go1.26.3 darwin/arm64`. The private archive was extracted from `git archive HEAD` at the base above, then `git apply --check` and `git apply` applied only the three fixture files' `git diff --binary HEAD`. Each archived fixture was compared byte-for-byte against the working copy. SHA-256: `base.tar` = `42bee0e987e422f6377d902f8dca39e987d1fbb514b3ad6431ebe04f6c52866b`; `fixture.patch` = `5d9cfc80f654b57d75873ee48433f7cff07455358e83ae3782b253e761aa3308`. The original profile was copied with only the private root substituted; reversing that substitution compared byte-identical to the original.

The four commands are given below with their common environment factored out. The per-command `.command` files contain the expanded invocations. `w` and the per-command home, temp and XDG directories were created with `umask 077`.

```bash
R=/private/tmp/jc.CEv2nk
run() (
  name=$1 module=$2 bridge=$3
  shift 3
  f=$R/$name
  cd "$R/archive/$module" || exit
  extra=()
  if [[ -n $bridge ]]; then extra=("CERCANO_RESUME_PROBE_BINARY=$bridge"); fi
  /usr/bin/env -i PATH=/opt/homebrew/bin:/usr/bin:/bin:/usr/sbin:/sbin \
    HOME="$f/home" TMPDIR="$f/tmp" XDG_CONFIG_HOME="$f/cfg" XDG_DATA_HOME="$f/data" \
    XDG_CACHE_HOME="$f/cache" XDG_STATE_HOME="$f/state" XDG_RUNTIME_DIR="$f/run" \
    CERCANO_DISABLE_CREDENTIALS=1 CERCANO_CLOSE_PROBE_WORKER_BASE="$R/w" \
    GOENV=off GOWORK=off GOTOOLCHAIN=local GOPROXY=off GOSUMDB=off GOVCS='*:off' \
    GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL=/dev/null GIT_TERMINAL_PROMPT=0 \
    GOMODCACHE=/Users/bryancostanich/go/pkg/mod GOCACHE=/private/tmp/cercano-lci.2t0foo/build-cache \
    "${extra[@]}" /usr/bin/sandbox-exec -f "$R/isolation.sb" /opt/homebrew/bin/go "$@"
)
run normal-build source/server '' test -c -o "$R/bin/normal" ./cmd/cercano
run normal-journey source/clients/cli "$R/bin/normal" test -json ./internal/ui -run '^TestOrdinaryCloseJourney$' -count=1 -timeout=120s
run race-build source/server '' test -race -c -o "$R/bin/race" ./cmd/cercano
run race-journey source/clients/cli "$R/bin/race" test -race -json ./internal/ui -run '^TestOrdinaryCloseJourney$' -count=1 -timeout=120s
```

| Command | Exit | Result |
| --- | ---: | --- |
| Normal bridge build | 0 | Built explicit bridge binary |
| Normal journey | 0 | Test PASS (5.65s); package PASS (6.571s); no skips |
| Race bridge build | 0 | Build metadata shows `-race=true` |
| Race journey | 0 | Test PASS (7.33s); package PASS (9.513s); no skips or race reports |

In the race run the CLI test used `go test -race`; the bridge used the `-race` test executable, which the fixture copies as `cercano` to launch the distinct worker process. After each run `find "$R/w" -mindepth 1` was empty, and `ls -ld "$R/w"` still showed `drwx------`. Raw commands, exits, JSONL, stderr and cleanup checks are in `/private/tmp/jc.CEv2nk/logs/`.

This verifies only the explicit CLI-model `/quit` and reopen journey using synthetic inference, production host construction, and the real worker socket. It is not installed-terminal, live-provider, crash-recovery, full-suite, or overall Phase 7 acceptance. No live operations, landing or push were performed.
