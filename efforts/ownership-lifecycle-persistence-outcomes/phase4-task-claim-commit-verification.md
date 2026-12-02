# Task start, terminal, and initial wake claim: lost SQLite replies

`TestPhase4TaskAndClaimCommitReplies` holds replies after real SQLite calls return and reads committed state over a separate connection. The double-loss case for `task_70eff428dc4a78553a9593368b297bd9` reads `running` while the `StartTask` reply is held, initiates intentional terminal close, and then drops the start reply. The executor is skipped. The real terminal write commits `failed` with the original start error and a pending, unclaimed notice before its reply is replaced with unknown evidence and a distinct persistence error.

| Reply | Durable task after close/resume | Executions / owned callbacks / source inference turns | Destination resume |
|---|---|---|---|
| Start and terminal lost | Failed with original start error; one pending, unclaimed notice | 0 / 0 / 0 | Refused with admission busy; exact original owner and epoch retained |
| Terminal lost | First completed result, pending, unclaimed | 1 / 0 / 0 | Refused; original owner and epoch retained |
| Initial claim lost | First completed result, pending, claimed | 1 / 1 / 0 | Refused; original owner and epoch retained |
| All acknowledged | First completed result, handled, claimed | 1 / 1 / 1 | Ready under a fresh epoch; old capability cannot append |

All cases produce zero destination inference turns. The acknowledged control closes after handling. In the double-loss case, close changes from pending to blocked, `Wait` and the manager's unresolved outcomes report the terminal persistence error, and the exact original task ticket remains sealed with one unknown terminal write and no pending writes or joins. The start failure is an execution error at this boundary, not a second unknown scoped write. Start and terminal write counts remain one each after ordinary resume is refused.

## Focused verification

Passed on darwin/arm64 (Go 1.26.3), from `source/server`. The normal package run reported `0.821s`; the five-repeat race run reported `16.779s`. Outer command timeout: 180 seconds. Exact invocation (Bash):

```bash
set -eu
root=$(mktemp -d)
trap 'rm -rf "$root"' EXIT
mkdir -p "$root"/{home,tmp,config,data,cache,state}
profile='(version 1) (allow default) (deny network*) (allow network* (local ip "localhost:*")) (allow network-outbound (remote ip "localhost:*"))'
offline() {
  sandbox-exec -p "$profile" env -i PATH="$(dirname "$(command -v go)"):/usr/bin:/bin" HOME="$root/home" TMPDIR="$root/tmp" XDG_CONFIG_HOME="$root/config" XDG_DATA_HOME="$root/data" XDG_CACHE_HOME="$root/cache" XDG_STATE_HOME="$root/state" CERCANO_DISABLE_CREDENTIALS=1 GOCACHE="$(go env GOCACHE)" GOMODCACHE="$(go env GOMODCACHE)" GOENV=off GOPROXY=off GOSUMDB=off GOTOOLCHAIN=local "$@"
}
re='^TestPhase4(TaskAndClaimCommitReplies|TaskStorageSQLite|CompletionWakeSQLite)$'
offline go test ./internal/server -run "$re" -count=1 -timeout=60s
offline go test -race ./internal/server -run "$re" -count=5 -timeout=120s
```

Limits: existing Go caches were reused offline; the sandbox allows loopback, and the fixtures use only their own loopback lifecycle endpoints. Databases and fixture state are disposable; providers and executors are in process, and the regression checks that credentials remain disabled. The faults discard application-level storage replies, not OS process death or SQLite commit failure. No-replay assertions cover the exercised completion and ordinary close/resume path, not arbitrary later recovery. No live host, whole-phase gate, or installed ledger callback was exercised.
