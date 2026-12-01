# Recovery receipt and resume readiness

A recovery receipt identifies a completed transition; it does not prove that the destination can still accept work. A successful confirmed retry now requires the receipt epoch, durable `owned` tuple, store-bound usable local capability, initialized ready bit, and open admission for the same conversation/host/epoch. It does not reacquire or reopen anything. Resume applies the same point-in-time ownership check before returning a ready response.

Resume rejects either launch field after control authentication and before entering the conversation gate. Its internal Acquire uses only target and conversation, retaining Acquire's separate authorization check. CLI reopen also sends requester and destination endpoint; contained confirmation sends requester, challenge and `confirm_original_recovery`. Those remain inputs to Resume. The development launcher and CLI delivery/abort use launch fields on Acquire; CLI management Acquire also has a distinct request shape. No shared-envelope allowlist or change to those RPCs.

## Verification

The new refusal tests use per-test temporary stores and local fixtures; the launch cases have no actionable receipt. Before the fix, closed admission, closed capability, released row and a different capability all yielded ready recovery receipt retries. Launch fields reached Acquire validation/dispatch; ordinary resume returned ready/current with a closed capability. All nine refusal cases passed after the fix. Existing tests cover valid lost-response retries, auth refusal (including the second Acquire check), consent and receipt flows.

From `source/server`, ran both normal and `-race` with `-count=1`:

```
go test ./internal/server ./internal/conversation -count=1 -run 'Test(RecoveryReceiptRequiresCurrentCapability|Resume|DestinationResume|DeadOwner|LiveRecoveryConsent|LiveSourceRecovery|LaunchReceipt|RecoveryUncertainOutcome|Ownership)'
```

Both packages passed both runs. No live operations or client/protocol changes.
