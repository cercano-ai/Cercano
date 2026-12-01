# Phase 7 verification: ordinary close and reopen after a completed turn

`TestOrdinaryCloseJourney` drives the CLI model and pinned client against two authenticated ordinary host graphs sharing one disposable SQLite store. The bridge uses the existing constructor fixture and installs the server test executable in the fixture generation. Its worker subprocess returns a synthetic answer and sends both persistence messages over the worker socket. The driver waits for Chat to finish, runs `/quit` and the resulting model's `CloseSession`, then uses latest-target discovery and ordinary resume. Neither host is killed to release ownership, and the test does not manipulate retained-work tickets.

Evidence: the destination epoch differs from the source epoch; a rename succeeds there while the still-connected source client gets the ownership rejection. Applying the reopen result yields the destination client without a force offer or pending confirmation. The destination model's attached-history commands restore exactly the original user and assistant turns and finish hydration. The worker records exactly one turn start, from a distinct PID that is absent after bridge teardown. The bridge receives an allowlisted environment, private HOME/config/temp paths and fixture tokens; the ordinary fixture substitutes offline dependencies.

Scope: model/transport acceptance, not launcher or PTY acceptance. The driver runs the relevant model commands rather than the entire UI event loop. Both host graphs live in one test-owned bridge process; the worker is a separate process. This checks absence of a client force offer and of a second executed turn, not a server-wide RPC trace. It does not cover closing mid-write, process death, or forced recovery.

Focused checks (from repository root, with cached modules):

```sh
set -eu
d=$(mktemp -d); trap 'rm -rf "$d"' EXIT
export GOPROXY=off
for flag in '' -race; do
  (cd source/server && go test $flag -c -o "$d/host" ./cmd/cercano)
  (cd source/clients/cli && CERCANO_RESUME_PROBE_BINARY="$d/host" \
    go test $flag ./internal/ui -run '^TestOrdinaryCloseJourney$' -count=2)
done
```

Passed twice normally and twice with both modules race-instrumented (`ok`, 10.981s and 15.859s respectively). Without the explicit server binary the UI test skips; a skip is not acceptance evidence.
