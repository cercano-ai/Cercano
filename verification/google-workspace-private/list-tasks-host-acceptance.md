# Offline `list_tasks` host acceptance

This is a separate opt-in test for the bounded `gtasks.tasks_tools.list_tasks`
capability under the [Workspace integration plan](../../efforts/google-workspace-integration/plan.md).
It does not select `list_task_lists`, change the common acceptance matrix, or
change default activation. The test drives the real strict agent permission
loop, fixture OAuth RPC, lifecycle, private MCP runtime, decorated tool, and
static Tasks discovery. The final resource HTTPS connection is synthetic.

- A configured Tasks write grant cannot substitute for the literal
  `https://www.googleapis.com/auth/tasks.readonly` scope. If the issuer omits
  the requested readonly grant, no credential is published. Neither path
  starts private tools or makes a resource attempt.
- For an active generation the permission prompt binds the exact tool and
  arguments. Denial leaves both the attempt and validated-action journals empty.
- Approval of a short page or an empty page with a continuation token makes
  exactly one bodyless `GET /tasks/v1/lists/offline_List-123/tasks`, with the
  requested `maxResults` and the five fixed query parameters. The opaque token
  survives as literal text; neither it nor a response link causes another
  request, and response links are not surfaced.
- Counts of 0 and 21 and a caller-supplied `page_token` fail with zero attempts.
  A response exceeding the requested item count or carrying a 513-character
  token fails after the single first-page GET, with no replay.
- Disconnect removes registration and drains the generation. Approving a
  call through the retained stale handle fails without another attempt.

## Maintained-source evidence — 2026-12-01

`5f525f34d3817a0086b165536bc645f1fd80a404`, upstream detached at
`6df4ad5a9fd1209f1e946c12cdffa64226b5f694`. The private stage
`scratch/list-tasks-host.lNpVizlz` contained 2,244 files byte-identical to the
checkpoint archive plus the two new test overlays, verified after both runs.
Preparation applied the pinned patches inside the stage only. The fixture
checks the prepared strict-copy digest
`8078e8fb72e7ab51149df57f34e99ced6e0437f7630662071e29b792b5294208`
(SHA-256 over concatenated sorted file entries: relative POSIX path, NUL,
raw file SHA-256 digest), the Tasks discovery digest, and dependency versions.

| Run, in order | Result (darwin/arm64, Go 1.26.3, CPython 3.13.9) | Stage log SHA-256 |
| --- | --- | --- |
| Normal | Parent + all 9 subtests passed, zero skips; package 15.142 s | `normal.log`: `b8ed3eb6a8883a3c1a1517ac20f394d5ea21e3c391996e89dc50fcb39d54a4c0` |
| Race | Parent + all 9 subtests passed, zero skips or race warnings; package 15.030 s | `race.log`: `f8fbb5d65a152b7a49462574e38135613567013e35363bf50939d4401fc0303d` |

The stage retains `prepare.log`, `run-acceptance.sh`, and
`acceptance-offline.sb`. The test sandbox denied external networking and
allowed only loopback fixture RPC and Unix sockets; it denied writes to the
archived source, staged runtime, and shared runtime. Python separately
journaled and blocked attempts to use real resource networking. Only synthetic
credentials and fixture resources were used; this is not installed-package,
live-account, or release acceptance.

## Reproduce

From the repository root, create a new mode-0700 `scratch/list-tasks-host.*`
stage. Extract `git archive 5f525f34d3817a0086b165536bc645f1fd80a404
source/server source/enterpriseapi source/proto verification/google-workspace-private`
there. Overlay only `source/server/internal/server/google_list_tasks_acceptance_test.go`
and `verification/google-workspace-private/list_tasks_acceptance_fixture.py`.

Under `$stage/scratch/google-upstream-runtime`, provision a clean detached
local clone at the upstream pin, independent private `python` and `venv`
directories using cached offline inputs, and the pinned `offline_runner.py`
that the preparer verifies. Ensure the venv interpreter and base prefix resolve
inside the staged `python` tree. Leave `strict-copy` absent, then run the
checkpoint's `source/server/integrations/google_workspace/upstream_prepare.py`
with **the stage as the working directory**, using the staged interpreter and
no external networking. Do not run the preparation from the worktree root.

With a prepopulated Go module cache, set `CERCANO_LIST_TASKS_HOST_ACCEPTANCE=1`,
`GOPROXY=off`, `GOSUMDB=off`, `GOTOOLCHAIN=local`, `GOWORK=off`, and `GOENV=off`.
Use a private `HOME` and `GOCACHE` and a short, private, ACL-free `TMPDIR` for
Unix socket paths. Run only under a network barrier permitting fixture
loopback and Unix sockets. Run the race command only after the normal run
passes without skips:

```sh
go -C "$stage/source/server" test -p=1 -parallel=1 -count=1 -v \
  -run '^TestGoogleListTasksHostAcceptance$' ./internal/server
go -C "$stage/source/server" test -race -p=1 -parallel=1 -count=1 -v \
  -run '^TestGoogleListTasksHostAcceptance$' ./internal/server
```

Require ten PASS lines per run (parent and nine subtests), no SKIP lines, and
no race warnings. The opt-in test skips by default.
