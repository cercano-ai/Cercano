# Offline browser preview verification — 2026-12-30

This slice covers simulated surfaces only. It does not authorize runtime activation or distribution. The existing Markdown opener remains the default. No browser engine, personal profile, live network receiver or credential store is required for these tests.

## Scope

- The workspace accepts an optional tab controller, with no production browser factory. An internal simulation entry point drives the existing pane. The header is application-owned, not page content. Test doubles report committed destinations. This is not evidence of native input, focus or display behavior.
- Generated previews accept preauthorized in-memory resources only. They use a unique synthetic origin and an initially empty set of network grants. The network decision takes supplied resolution results, not a live resolver; IPv6 is denied. The policy alone cannot constrain a real transport.
- Temporary sessions are lifetime tokens, not persistent storage. Disposal cancels control. The routing decision checks activation, chat identity, row currency and HTTPS syntax. It never opens a link.
- The control model uses synthetic ownership and approvals. The server's broker owner (conversation, host, epoch) and task lookup are not a browser grant. No broker endpoint or model action is enabled. The simulated policy checks validity at dispatch; it does not perform operations on a page.

## Offline results

From `source/clients`, on .NET 10, 228 passed, 0 failed, 0 skipped:

```sh
CERCANO_DISABLE_CREDENTIALS=1 dotnet test desktop.tests -c Release --no-restore --filter 'FullyQualifiedName~Browser|FullyQualifiedName~GeneratedPreviewPolicyTests|FullyQualifiedName~MarkdownLinkRoutingTests|FullyQualifiedName~WorkspaceDocumentTests|FullyQualifiedName~MarkdownDestinationTests'
```

The simulated workspace tests cover retry, current origin after redirect, rejected wrong-site and stale-session grants, tab and chat changes, takeover, late callbacks and shutdown. The header compiled; tests exercise its view model, not a live window. The local host label and per-controller epoch in tests are not authenticated server identities. A real broker must also enforce exclusivity across controllers. This is a focused regression set, not the full desktop suite.

## Follow-up: resource and confirmation checks

On 2026-12-30 the same command with `FullyQualifiedName~GeneratedPreview` in place of `FullyQualifiedName~GeneratedPreviewPolicyTests` passed 260 tests (0 failed, 0 skipped). This includes new tests for immutable resource snapshots, link and pipe rejection on macOS, limits, cancellation and single-use confirmation bound to the element, action and arguments. Windows and Linux file checks were not run. The current permission inputs are synthetic. See [isolated session](isolated-session.md) for why the rebuilt package did not run.

## Required before native acceptance

- Verify supported engine and patches, Keychain isolation without prompts, session protection, helper signatures and sandbox enforcement. Resolve the duplicate macOS class warning. Keep retention disabled. The earlier packaged probe results in plan.md do not prove these requirements.
- Connect a verified adapter, enforce trusted file authorization and bounded reads, and bind all requests and redirects to verified addresses. Test frames, workers, cache, permissions, downloads, navigation and denied traffic against controlled receivers. Verify native storage isolation and clearing, including crash recovery.
- Verify actual display, gestures, text selection, focus, reading position, fallback, restart, repeated shutdown and process lifetime. Verify authenticated task ownership, sensitive target confirmation, secret filtering and immediate cancellation through the shared broker before enabling agent actions.
- Repeat packaged regression and update recovery checks. No default link change or deployment is authorized by this record.
