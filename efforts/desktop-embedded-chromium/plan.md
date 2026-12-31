# Embedded Chromium in the desktop preview pane

Use the approved [specification](spec.md) as the acceptance contract. Paths below are relative to source/clients/ unless stated otherwise. Use synthetic sites, disposable profiles and isolated test workspaces. Keep existing link behavior until the relevant protections pass. Record native results separately from headless results. This plan does not authorize distribution.

**Execution workspace:** `../Cercano-desktop-embedded-chromium`. Use the progress and task status in that worktree’s copy of this plan. Resume from the three successful restricted post-load shutdown tests, not from the original checklist below.

**Next steps, in order**

1. **Close during startup.** In `desktop.cefcheck/` and `desktop.nativecheck/cef/`, close the pane after Chromium accepts creation but before `OnAfterCreated`, then repeat during loading. Record callback order. Pass when no callback touches a detached view, each created browser closes once, and no helpers or temporary profiles remain.
2. **Recover from a shutdown timeout.** Simulate a missing close confirmation. Require exit code 3 without a crash. Keep the disposable profile while any test process can use it. Verify the runner removes only that profile after all test processes exit and reports any cleanup failure.
3. **Recover from renderer failure.** In the isolated test app, interrupt the test renderer. Verify the host stays responsive, old callbacks cannot update the replacement, and explicit retry creates a working sandboxed renderer. Check process counts before launch and after teardown.
4. **Finish native interaction checks.** On the isolated desktop, verify typing and composition, pointer and scrolling, focus return, resize across display scales, overlays and hide/show. Confirm the browser stays below the trusted header. Repeat certificate rejection and sandbox checks on this build. Record visual results separately from automated checks.
5. **Test the actual Cercano pane.** After the native, engine and storage prerequisites pass, connect `IBrowserSurface` in a test-only workspace with synthetic chats. Verify tab and chat switching, crash recovery, retry and shutdown. Confirm document-only chats start no browser processes. Keep production link routing unchanged until the later security checks pass.

## Phase 1 — Prove native compatibility on Apple Silicon

Objective: verify a maintained Chromium Embedded Framework (CEF) integration before coupling it to the workspace. Files: desktop.nativecheck/, desktop/Cercano.Desktop.csproj, desktop/build-mac-app.sh, new browser build manifest and native check fixtures. Tests: native sandbox, input, rendering, shutdown and process failure checks.

- [ ] Verify current Avalonia and .NET versions, upstream CEF security support, binding compatibility, licensing, helper layout and signing requirements. Record versions, sources, notices and verified artifact hashes. Keep binary build output out of Git.
- [ ] Build a minimal packaged native window using the same Avalonia startup and packaging conventions as desktop. Use a local synthetic page only. Confirm sandbox enforcement in the actual child processes, certificate validation and absence of public debugging ports.
- [ ] Exercise keyboard and composition input, pointer, scrolling, focus return, resize, display scale changes, overlays, tab hide/show, renderer failure, recreation and termination. Record process counts before launch and after teardown.
- [ ] Stop for review if a maintained binding, sandboxed helpers or native integration cannot meet the specification. Do not proceed with an obsolete engine, disabled protection or a substitute engine.

## Phase 2 — Add the browser lifecycle to preview tabs

Objective: add a browser surface without changing existing link defaults. Files: desktop/WorkspaceImages.cs, PaneLayout.cs, MainWindow.axaml and code-behind, DesktopApp.cs, new browser runtime and tab types, desktop.tests/ and desktop.windowtests/. Tests: fake runtime lifecycle and real Avalonia pane interactions.

- [ ] Test lazy startup, per-chat tab identity, switching, stale callbacks, close during load, crash, retry and shutdown. Verify no browser processes for chats with only documents, images and tool output.
- [ ] Integrate the proven runtime behind a testable browser interface. Bind events to the owning conversation, tab and current navigation. Release browser resources on closure and ignore late results.
- [ ] Add trusted header controls outside page content for actual origin, session state, control status, takeover, close and error recovery. Do not show a permanent navigation bar. Keep unavailable actions disabled.
- [ ] Verify existing previews, chat draft, text selection, reading position and keyboard focus survive tab changes and a browser failure.

## Phase 3 — Isolate generated HTML and enforce network rules

Objective: run interactive generated pages with only authorized resources. Files: desktop/WorkspaceDocument.cs, WorkspaceMarkdownLinks.cs, new preview resource and request policy types, native browser adapters and sibling tests. Tests: temporary file trees, instrumented network fixtures and native browser requests.

- [ ] Define the authorized preview file set from trusted workspace permissions. Reuse containment, no-follow and bounded regular-file reads. Reject undeclared files, traversal, aliases and unsafe types. Do not expose a filesystem root or application bridge.
- [ ] Give each generated preview an isolated origin and temporary context. Test local scripts, styles and images with no external traffic. Deny network access before first page load.
- [ ] Add explicit grants for exact external origins for this preview session only. Check destinations after redirects and address resolution. Prevent implicit access to local services and private networks. Revoke grants on teardown.
- [ ] Test frames, workers, fetches, sockets, subresources, redirects and cached state against a controlled receiver. Verify denied traffic never reaches it. Test certificate errors, unsafe schemes, pop-ups, downloads, device requests and external launches. Stop if any required path cannot be enforced.

## Phase 4 — Protect website sessions

Objective: isolate website data by conversation and make protected retention optional. Files: new desktop browser session and settings types, desktop/GeneralSettings.cs, existing secure storage integration under source/server/internal/secrets/ and its authorized service boundary as needed, sibling tests. Tests: two chats on one site, restart, clearing, key loss and failed writes.

- [ ] Use disposable website contexts by default, separate from generated pages and personal profiles. Verify cookies, local storage, caches and service workers cannot leak across conversations.
- [ ] Verify the existing secure storage can protect conversation-specific keys without exposing them to models or pages. Check protection of all persisted session data, temporary files and crash remnants. If unavailable, keep sessions temporary and explain why.
- [ ] Add explicit retention opt-in and Clear site data. Invalidate active sessions, pending writes and stored material when clearing. Verify restart restores only opted-in protected data and never restores control grants.
- [ ] Inspect synthetic canaries in diagnostics, history, restart drafts and unprotected files. Treat leakage as a blocker. Do not mark persistent sign-in complete until native protection and clearing pass.

## Phase 5 — Route links and generated pages into the pane

Objective: expose safe interactive previews on explicit activation. Files: desktop/WorkspaceMarkdownLinks.cs, MarkdownLinkInteraction.cs, MainWindow.axaml, desktop.tests/MarkdownLinkRoutingTests.cs, desktop.windowtests/MarkdownLinkWindowTests.cs and new browser tests. Tests: real pointer activation in prose and tables, keyboard access, external alternative and failure recovery.

- [ ] Update routing tests for the intended default. Open validated HTTPS links in the selected conversation's browser preview. Route authorized HTML through the isolated generated-page path. Preserve document anchors, raster images, tool tabs and Copy link.
- [ ] Provide Open in system browser only on explicit user action for validated web destinations. Keep account authentication flows unchanged. Never navigate on drag, streaming redraw, history replay or stale activation.
- [ ] Verify trusted origin updates across redirects, readable errors, retry and no automatic external fallback. Confirm chat stays usable if Chromium is unavailable.

## Phase 6 — Authorize agent observation and control

Objective: allow an agent to operate the visible tab through the shared authorization boundary. Files: source/proto/agent.proto and generated bindings if needed, source/server/internal/{capabilities,hostsvc,server}/, desktop/AgentSession.cs, ToolPrompt.cs and browser control types. Tests: server authorization, loopback integration, Avalonia takeover and native action cancellation.

- [ ] Verify the available broker and task identity contracts on this branch. Document missing capabilities before extending them. Do not assume native observation grants control or introduce an independent approval channel.
- [ ] Bind each grant to trusted ownership, conversation, task, one designated tab, site and live session. Require approval before observation or interaction. Reject viewer requests, forged or stale bindings, concurrent controllers and cross-task reuse.
- [ ] Implement bounded page inspection, navigation, click, type and scroll operations. Exclude credentials and secret fields, arbitrary scripts and browser storage access. Treat page text as untrusted data. Keep credential entry with the user.
- [ ] Require fresh approval for site changes and exact confirmation for sensitive actions. Pause uncertain actions for user review. Revalidate the target immediately before dispatch, including after navigation or a pending confirmation.
- [ ] Show control status and Take control outside the page. Test takeover during queued work, cancellation, task end, session loss, closure and restart. Reject stale callbacks and commands after revocation. Verify the same visible tab reflects authorized actions.

## Phase 7 — Verify packaging and urgent security updates

Objective: prove that a complete and matched browser bundle can be installed and replaced safely. Files: desktop/build-mac-app.sh, update-desktop.py, UpdateLaunch.cs, browser manifest, repository .github/workflows/ci.yml and docs/features/desktop/{README,launch}.md. Tests: clean packaged launch, interrupted replacement, version checks and full desktop regression.

- [ ] Package the verified runtime, helpers, resources and notices together. Validate integrity, architecture and version compatibility before activation. Ensure missing or mismatched components disable browser use without disabling chat.
- [ ] Launch outside the checkout on Apple Silicon. Repeat native sandbox, isolation, navigation, input, takeover, crash and exit checks. Record any untested platform explicitly.
- [ ] Rehearse an expedited version change with two verified bundles. Interrupt replacement, test recovery and check the installed engine and helper versions. Document advisory monitoring responsibility, urgent release steps and suspension of affected browsing when no safe build is available.
- [ ] Run dotnet test source/clients/desktop.tests -c Release and dotnet test source/clients/desktop.windowtests -c Release from the repository root, plus affected Go service and authorization tests. Keep native checks distinct in the verification record.
- [ ] Document controls, session lifetime, clearing, offline grants, limitations and recovery. Map each specification criterion to evidence or an explicit blocker. Report readiness without publishing or pushing.
