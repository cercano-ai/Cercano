# Offline `get_task` host acceptance

Reviewed integration source: `39f4d918e1c1`. This is a separate, opt-in
one-tool fixture using the existing seven-app host/permission harness. It runs
the pinned, patched upstream Tasks tool through the private MCP host, with a
synthetic response at the final HTTPS connection. It does not expand the
historical fifteen-tool fixture or provide package, default activation, or live
Google evidence.

- A synthetic `tasks` write grant without `tasks.readonly` connects through the
  offline OAuth fixture but cannot start private tools (`ErrScopes`); no tool
  is published and both resource journals stay empty.
- With the literal `https://www.googleapis.com/auth/tasks.readonly` grant
  (plus `openid` and `email`), the strict permission prompt binds the exact
  `task_list_id=offline-list_1` and `task_id=offline-task_2`. Denial leaves both
  the attempted-send and validated-action journals empty.
- One approval produces exactly one attempt and one validated bodyless
  `GET https://tasks.googleapis.com/tasks/v1/lists/offline-list_1/tasks/offline-task_2?alt=json`.
  The result contains the synthetic notes and both returned links (one
  same-origin, one external); the send count stays at one.
- Client disconnect clears readiness and discovery, drains the owned child,
  and makes an approved invocation through the retained tool handle fail
  without adding a send.

## Executed verification

Run sequentially from the repo root on darwin/arm64 with Go 1.26.3 and the
existing prepared venv and strict copy (neither regenerated):

```sh
CERCANO_PRIVATE_UPSTREAM_PYTHON="$PWD/scratch/google-upstream-runtime/venv/bin/python" GOPROXY=off GOSUMDB=off go -C source/server test ./internal/server -run '^TestGoogleTasksGetHostAcceptance$' -count=1 -v
CERCANO_PRIVATE_UPSTREAM_PYTHON="$PWD/scratch/google-upstream-runtime/venv/bin/python" GOPROXY=off GOSUMDB=off go -C source/server test -race ./internal/server -run '^TestGoogleTasksGetHostAcceptance$' -count=1 -v
```

| Run | Exit | Result | Go package time |
| --- | --- | --- | --- |
| Normal | 0 | Parent and both subtests PASS; none skipped | 2.611 s |
| Race | 0 | Parent and both subtests PASS; none skipped; no race report | 3.713 s |

In both runs, verbose output showed `write-grant-is-not-readonly` and
`permission-and-disconnect` running and passing.
