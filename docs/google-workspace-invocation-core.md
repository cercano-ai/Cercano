# Strict invocation core — bounded offline checkpoint

The shared request-bound service construction core is implemented without expanding the active tool ceiling: only `gtasks.tasks_tools.list_task_lists` remains accepted by `ApprovedToolPolicy`.

The core validates named service bindings and hidden identity parameters, preflights required grants before service construction, binds credential use to the live invocation/request, and closes constructed services on success, failure and cancellation. It does not authorize additional services, operations or destinations by itself. Future service policy modules require independent review and actual upstream-tool acceptance before registration.

## Verification

The maintained `source/server/integrations/google_workspace/upstream_run_offline.sh` now selects both `upstream_test_strict.py` and `upstream_test_invocation_core.py`. Implementation and independent review each recorded 69 passing tests (53 existing strict cases plus 16 core cases), five preparation regressions in normal mode and five under optimization, and zero blocked audit events. Independent review additionally recorded 31 adversarial probes passing. Detailed local evidence is in `scratch/google-invocation-review.md` and `scratch/google-core-test-wiring.md`.

This is bounded Python/offline evidence, not a native sandbox guarantee, broad seven-app acceptance, installed-runtime proof, live Google authorization or release approval. Existing private-channel, credential-ownership, action-permission and no-replay boundaries remain unchanged. Shared runtime preparation and tests must run sequentially.
