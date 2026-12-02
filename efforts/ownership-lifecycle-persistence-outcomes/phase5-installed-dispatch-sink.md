# Phase 5: installed dispatch sink pre-entry rejection

The prepared-worker sink still resolves the event conversation against the original ownership authority before writing. For a result-capable store it uses the result of that one append and skips generic failure accounting only for `OutcomeNotEntered`, returning the original error. For other evidence and error-only stores it preserves conservative failure accounting. It does not clear or reconcile any existing failure. No worker protocol or SQLite contract changed.

The installed-process fixture ensures `dispatch-child` under `parent` before sending `seq=0`. It observes the one real SQLite append and checks `OutcomeNotEntered`, zero dispatch rows, and durable child release. The clean case also resumes the released parent in a replacement process. The independent case first commits a parent autonomy create in a separate prepared turn and loses its acknowledgement; it checks that the committed row and the same sealed ticket with one unknown write survive, the parent retains original authority, and replacement resume refuses ordinary acquisition. The dispatch turn must fail with the established sanitized rejection or EOF if unsafe retirement closes the transport before acknowledgment.

## Verification

Ran from a disposable `git archive 3df5687` tree with only the fixture copied in for red, then the corrected `prepared_worker.go` copied in for green. The wrapper ran Go from that tree's `source/server` with an empty inherited environment, temporary HOME/TMPDIR/XDG directories and build cache, the existing read-only module cache, `CERCANO_DISABLE_CREDENTIALS=1`, `GOENV=off`, `GOWORK=off`, `GOTOOLCHAIN=local`, `GOPROXY=off`, `GOSUMDB=off`, `GOVCS=*:off`, and Git prompt/config disabled. The macOS sandbox denied external networking (allowed fixture loopback and Unix sockets), access under `/Users` except module-cache reads, and keychain service lookups.

Commands (`$run` is that disposable wrapper):

```sh
"$run" test ./internal/server -run '^TestProcessCloseInstalledCallbacks$/^dispatch-(invalid|independent-unknown)$' -count=1 -v -timeout=90s
regex='^(TestProcessCloseInstalledCallbacks|TestPreparedWorkerNestedStream|TestPreparedWorkerDescendantAuthorityIsolation|TestDispatchEvent.*|TestDispatchChildAuthorization)$'
"$run" test ./internal/server ./internal/worker ./internal/conversation -run "$regex" -count=1 -timeout=120s
"$run" test -race ./internal/server ./internal/worker ./internal/conversation -run "$regex" -count=1 -timeout=120s
```

Red exited 1: both dispatch cases reached SQLite's pre-entry rejection with zero rows, then failed because the child remained owned. Both post-fix commands passed, including all modes of the installed-close fixture. These are focused suites, not whole-package or whole-phase verification. The worker peer is synthetic; the host runner, callback installation, SQLite, and authenticated control transport are production paths. The lost-ack injection follows an actual commit but does not test crash recovery. No live operations were used.
