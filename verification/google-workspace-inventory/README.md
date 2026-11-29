# Offline pinned-source inventory

This directory is a **static engineering artifact**, not runtime policy or consent approval. It inventories the reviewed source-present named-tool catalog and bounded registration syntax in upstream pin `6df4ad5a9fd1209f1e946c12cdffa64226b5f694`; runtime imports, tier selection, environment filtering and availability are not simulated.

## Reproduce locally

From the worktree root, using standard-library Python 3.10+ and local Git only:

```sh
python3 verification/google-workspace-inventory/extract.py
python3 -m unittest discover -s verification/google-workspace-inventory -v
python3 verification/google-workspace-inventory/extract.py --check
```

`extract.py` parses source with `ast`, reads Git HEAD, and writes only `inventory.json` and `REPORT.md` here. It does not import upstream, execute source, install dependencies or access the network. `--check` writes nothing. Review drift before regeneration; do not blindly replace the snapshot when changing pins.

## Extraction contract

- Traverse production Python files recursively (exclude tests, hidden directories and caches); retain their SHA-256 hashes. Detect `.tool`, `.add_tool` and `.register_tool` call sites. Snapshot changes catch unknown registration forms in changed source even when the parser cannot expand them.
- Inventory 112 directly decorated functions plus six comment tools from three literal factory invocations. The two factory registration sites are expanded by file-id branch; imported Sheets comment insertion callback is explicitly traced. `conditional_tool` has one generic registration site and no call sites in this pin, so contributes no additional named tool. `registration_sites` retains its existing schema and 115 **attribute-call syntax** sites, not an exhaustive registration-path claim. The additive `registration_alias_paths` exception ledger records `core/server.py:448`'s `register` binding and forwarding calls at 450/453/463/467, plus `core/tool_registry.py:125/129`'s `original_tool`/returned `original_decorator` bindings, calls at 129/135 and wrapper installation at 139. These six calls are non-additive wrapper plumbing, not extra named tools. The ledger checks reviewed AST binding expressions and enumerates calls through these aliases within their owning functions (including nested wrappers); it is not general alias resolution. Regression tests guard the exact reviewed pin's sites. These counts are deliberate pin-specific review guards, not universal expectations for future pins.
- Resolve module-level constants, literal containers and imported constants through a bounded fixed point. Resolve scope aliases exactly through `auth.service_decorator.SCOPE_GROUPS` (`auth/service_decorator.py:624-691`). No `eval`, arbitrary expression folding or assumptions that scope labels equal service names.
- Follow named local/imported helper references, including nested definitions and callbacks passed to `asyncio.to_thread`. Do not traverse common auth/error wrappers as if their generic behavior were each tool's resource policy. Instance methods, callable aliases and arbitrary dataflow remain unknown. Conservative closure can include branches never executed together.
- Use an explicit module-family/API-identifier mapping for own-service versus cross-service dependencies, including `gmail` → `gmail`, `gappsscript` → `script`, `gcontacts` → `people`, and `gsearch` → `customsearch`. Apply the same mapping after comment-factory expansion; genuine Drive dependencies remain cross-service.
- Expand Apps Script action-to-service/scope dispatch explicitly. Record Gmail's body-level grant check separately from its decorator. Dynamic flags do **not** certify every other body is scope-independent: `scope_completeness` remains unknown throughout.
- Preserve decorators, signature AST, docstring feature summary, scope requirements, helper citations, calls, literal URLs and explicit HTTP method expressions per tool. A source URL is **not** an allowed destination (it may be a returned link or template). Discovery method names are **not** HTTP methods.
- Effect/media/filesystem flags are **call-name indicators**, with evidence; they are not semantic claims. For example `.append`, `.update`, `.remove` can operate on in-memory containers; `open` can be read-only. False positives are intentional triage leads. Absence is unknown, never a safe/no-effect assertion. Source call chains provide the evidence needed for subsequent precise per-operation review.
- Dispositions reflect the effort scope, not runtime support. Only `list_task_lists` is labeled historical implemented sample, based on `efforts/google-workspace-integration/spec.md:27-29`; this run does not reverify it. Seven-app tools are candidates, wider services deferred, `start_google_auth` excluded. Administrator, impersonation and domain-wide delegation branches are excluded globally, not assumed safe because a containing tool is a candidate.

## Files

- `inventory.json`: complete machine-readable per-tool evidence and source hashes.
- `REPORT.md`: generated human table, counts and known seven-app scope union lower bound.
- `test_inventory.py`: pin/snapshot/report drift, registration accounting, scope/factory/helper regressions, dynamic scope checks, conservative unknowns and citation validity.
- `../../scratch/google-broad-inventory.md`: bounded completion report, implementation suggestions and remaining blockers.

Unknown metadata must fail closed in a future strict runtime implementation. This directory does not implement or test that runtime enforcement.
