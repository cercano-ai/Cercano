# Phase 4: macOS Cua helper evidence

`macos-helper.evidence.json` is an offline candidate record, modeled on the
llama baseline metadata gate. `darwin-arm64` is the intended target, not an
observed archive architecture. The upstream source revision used for request
construction and the historical Cua version are separate observations; neither
pins an archive or establishes source-to-artifact correspondence.

From the repository root:

```sh
python3 -B scripts/cua_helper_evidence.py
python3 -B scripts/cua_helper_evidence.py --require-qualified
python3 -B scripts/test-cua-helper-evidence.py
```

The default check exits **0** for metadata validity only. `--require-qualified`
exits **3** for the valid but unqualified record. Invalid or unreadable metadata
exits **1**; invalid CLI arguments exit **2**. An optional positional argument
selects a local UTF-8 JSON record (regular file, at most 8 KiB). The validator
reads only that file; it does not follow the evidence references or inspect an
artifact.

The closed v1 schema accepts only the reviewed observations and requires all
release-evidence fields to be `null` (not established, not an exclusion claim).
Artifact identity, pin, architecture, and digest; source correspondence;
licenses/notices; and optional-component exclusions remain unverified. V1
cannot qualify any record. Real evidence and a reviewed schema change are
required before qualification; this check is not wired into packaging or CI.
