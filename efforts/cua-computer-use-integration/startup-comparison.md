# Broker startup comparison

Source-only review, updated 2026-11-28: the user explicitly approved detached first-client broker startup and a bounded reusable coordinator slice with an injected platform boundary. This approves the startup choice, not a native launch implementation, registration, installation, authentication policy, or live trials. The earlier recommendation to prefer a LaunchAgent merely for independent lifetime was withdrawn. The coordinator and fake-platform evidence are documented in `source/computeruse/internal/startup/README.md`; native acceptance remains outstanding.

## Separate the questions

Startup demand can come from the first client in either design. Direct spawn versus launchd activation determines launch ownership, not desktop authorization. In either case the broker owns attachment tracking, idle drain, operation records and private-helper supervision. Neither process detachment nor a registered job proves the intended GUI session, enrolled identity, consent, safe recovery, or helper cleanup after broker death.

## Evidence and trade-offs

The approved spec permits first-requester launch and requires lifetime independence from that requester (`spec.md:46–56`). Existing `source/server/internal/modelhost/ensure.go:232–374` and `detach_unix.go:7–10` demonstrate direct non-context-bound launch, independent working directory/output, process release and Unix session detachment. This is an implementation precedent, not computer-use acceptance.

Reuse the coordination shape: bounded launch exclusion, recheck under exclusion, one launch attempt, bounded readiness wait. Do not copy modelhost's classification of record/dial/authentication failures as not-live (`ensure.go:174–214`) or its older-host replacement policy. For computer use, unresponsive, unauthenticated, unsafe and incompatible candidates must not become permission to replace, kill or unlink them. The native implementation needs an explicit rule for establishing absence; a failed connection alone is insufficient.

| Requirement | Detached first-client startup | Demand-activated LaunchAgent |
|---|---|---|
| Launch ownership | Component implements launch exclusion and readiness publication | OS manages registered job activation |
| Client exit | Broker can outlive launcher; test actual detached launch path | Job lifetime is independent of requesting client |
| GUI context | Inherited context needs explicit validation; detachment does not select a GUI session | Targeted login-domain launch may provide a useful context anchor; correct selection and peer binding remain unproved |
| Recovery | Next demand can relaunch after established absence | Next demand can activate; automatic restart is a separate policy, not inherent to demand activation |
| Installation | No persistent job registration | Registration, possible approval, bundle/job path consistency, repair and unregister handling |
| Shared lifecycle | Broker still owns attachment, idle, drain and helper rules | Same rules remain necessary |
| Upgrade | Preserve active incompatible broker and exact identity/grants | Same requirement plus registered job/version coordination |

`session-rendezvous-findings.md:7–36` records source-backed launchd capabilities and the flat GUI/user Mach-name lookup caveat. A login-domain job is the strongest case for launchd, but discovery does not authenticate GUI membership. Signing, Keychain and desktop-permission attribution must be verified under the shipped path for either design (`spec.md:60–66,84–90`). No new runtime tests were performed for this comparison.

## Recommended baseline and reversal criterion

Continue with detached first-client startup as the design baseline. Do not add persistent registration merely to outlive the CLI. Prefer a LaunchAgent only if supported platform evidence demonstrates a required launch-context or supervision benefit that direct launch cannot provide without equivalent or greater machinery. Do not claim that current evidence rules out that possibility.

The hardest objection to direct launch is that legitimate clients can inherit different bootstrap/GUI contexts. A correct detached lifetime is not a correct desktop selection. Native authorization remains gated on that separate design and verification.

## Concrete implementation outline, not native acceptance

1. Resolve a validated runtime scope; fail closed when session selection is unresolved.
2. Classify discovery as absent, starting, compatible, incompatible, uncertain or unsafe. Only established absence permits startup.
3. Acquire scoped startup exclusion and recheck. Broker must also own singleton exclusion through publication/lifetime; launcher exclusion alone cannot survive launcher death safely.
4. Launch once and wait boundedly for a fresh incarnation. Caller cancellation ends its wait, not shared broker lifetime; do not blindly relaunch after timeout.
5. Authenticate and negotiate before attachment. Attachment does not itself establish desktop readiness or consent.
6. Serialize attachment versus idle drain. Helper uncertainty or active work prevents a falsely clean shutdown.
7. Remove only the exiting incarnation's publication. Never delete a successor's state or replay old-incarnation operations.

Exact native endpoint/lock mechanisms, idle timings, crash/recovery storage and session admission are not selected by this outline. Synthetic tests with injected authority and fake publication/clock adapters can test concurrent startup, launcher exit, failure classification, idle/attach races, stale publication cleanup and incompatible-client refusal without granting native authority.

## Evidence limits

The original delegated comparison inspected source only and ran no native APIs or tests. The approved follow-on adds a reusable coordinator and injected fake-platform tests, not a native launch implementation or registration change. Existing component tests and interoperability gates do not establish detached broker deployment, LaunchAgent behavior, TCC attribution, native authentication or platform acceptance.
