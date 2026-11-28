# Independent component baseline — 2026-11-27

From the feature worktree root:

```text
python3 -B source/computeruse/scripts/verify.py
```

Parent execution passed (exit 0, 7.475 seconds): five Python executable-override regressions; two reproducible-generation checks; Go race tests, vet and consumer build/checks; .NET build with zero warnings/errors and shared fingerprint/identity/wire/mismatch checks. Restore reported projects already up to date. The verifier reported offline generation/layout verification PASS.

No test failure was observed in this run; there is no new-versus-pre-existing failure attribution to make. This baseline covers the existing independent component only, not unrelated server/CLI modules. It does not prove production authentication, attachment, native endpoint protection, desktop readiness, retention, signing, native Windows execution or desktop acceptance. No credential-store or desktop action was performed.
