# Inactive service-policy recovery

## Tasks / Calendar checkpoint — 2026-11-29

Interrupted implementation tasks left standalone policy modules, not integrated
Workspace support. `policy_tasks_calendar.py` is pure, inactive groundwork:
it selects finite source-bound arguments and validates modeled calls. It is not
registered by the strict factory and does not grant credentials or permissions.

Recovery added 12 stdlib unit tests. The initial run reproduced acceptance of an
embedded newline in a URL and an uncaught malformed-authority parsing error.
The correction rejects URL whitespace/control characters before parsing and
converts parsing failures to `Rejected`. All 12 tests then passed with
`/usr/bin/python3 -B -m unittest test_policy_tasks_calendar` from
`source/server/integrations/google_workspace`. Independent bounded review reran
these tests and additional body/method/authority/injection probes and found no
blocker to an **inactive, unintegrated** checkpoint.

This is not broad Calendar or mutation parity, actual upstream execution, or
packaged-runtime acceptance. Runtime integration must still enforce trusted
policy and actual granted scopes, hidden identity/service arguments, response
provenance, call ordering and budgets, single-attempt mutation behavior, and the
existing private transport/credential boundary. No additional tool is enabled.

Detailed scratch evidence: `scratch/google-policy-recovery-tests.md` (pre-fix
failures) and `scratch/google-tasks-calendar-recovery-review.md` (post-fix review).

## Gmail and document-service groundwork

A further 20 stdlib tests cover representative Gmail read/write selection and
Drive/Docs/Sheets/Slides selection, optional folder scope preflight, injected
arguments, and denied media/destination branches. On the system Python 3.9,
Gmail's strict query parser rejected an empty query. A reproduced fix explicitly
maps an absent query to zero pairs; nonempty queries still use strict parsing.
All 32 recovery tests pass together. Independent bounded review reran the 20
additional tests and probed MIME mutations and document placement transitions,
finding no blocker to an inactive groundwork checkpoint.

The validators have different interfaces and are not yet interchangeable runtime
authority. In particular, actual discovery URL/query serialization, trusted
source-operation identity, response-dependent transitions, and one-shot execution
must be integrated and tested. These tests do not run actual upstream tools.
Scratch review: `scratch/google-documents-gmail-recovery-review.md`.
