# Embedded Chromium in the desktop preview pane

Use the approved [specification](spec.md) as the acceptance contract. Paths below are relative to source/clients/ unless stated otherwise. Use synthetic sites, disposable profiles and isolated test workspaces. Keep existing link behavior until the relevant protections pass. Record native results separately from headless results. This plan does not authorize distribution.

## Status and next steps — 2026-12-30

**The desktop preview pane works with simulated browser tabs only.** The standalone test app can render a page, but Cercano does not load Chromium. Existing links still open as before. No runtime is approved for release.

| Phase | Evidence so far | What remains |
|---|---|---|
| 1. Native compatibility | The earlier isolated test passed rendering, certificate rejection, helper sandbox and exit checks. Both launches requested the shared Keychain item. | Verify the revised storage settings on first and repeat launches. Resolve the duplicate `ExtensionDropdownHandler` warning. Test input, focus, scaling, renderer recovery and repeated shutdown. |
| 2. Preview pane | Simulated tabs exercise selection, closure, retry, trusted origin display and takeover. | Implement the native surface behind `IBrowserSurface`. Report the actual address after redirects. Verify resizing, keyboard, scrolling and focus in the real pane. |
| 3. Generated pages | Offline tests cover authorized in-memory resources, exact origin grants and address checks. | Bind trusted file access and enforce the policy on every native request. Verify that denied traffic never reaches a controlled receiver. |
| 4. Sessions | Test app revision `d0fee4c3e28f` builds with dedicated Keychain names and a separate in-memory browser context. **It has not run.** | Check for unexpected prompts, encryption availability, isolation between chats and complete data clearing. Keep retention disabled. |
| 5. Routing | Tests cover deliberate activation and stale links. Production routing is unchanged. | Connect safe destinations only after protections pass. Test real pointer and keyboard actions and the explicit system-browser option. |
| 6. Agent access | Simulated grants reject stale or wrong-site commands and support takeover. | Bind grants to the shared authorization service, filter sensitive data and test cancellation during real actions. No agent browser access is enabled. |
| 7. Packaging | The locally signed test bundle passed architecture, version, helper, resource, notice and signature checks. Damaged copies were rejected. | Package the actual Cercano app, verify clean installation and update recovery, run full regressions and complete release signing and notarization. |

**Latest offline run (2026-12-30):** 260 selected tests passed, none failed or skipped. `afa422a3e7fd` added bounded snapshots of preauthorized files, not a new permission source. `f78b2f0d9896` binds each simulated confirmation to one operation, not a live approval channel. The application still needs to supply trusted file authorizations and broker decisions.

**Patched probe passed; desktop activation still gated.** The test-only Avalonia rename in [PR 23403](https://github.com/AvaloniaUI/Avalonia/pull/23403) resolved the class conflict in the probe. The user reported no Keychain prompts. Three runs returned to zero processes and both Save dialogs returned cancellation. See the [isolated session record](isolated-session.md) for exact coverage. This supersedes the earlier stock probe observations below, not the native acceptance requirements. The actual desktop still uses the official library. Continue testing the real pane with stand-in content only. Verify the remaining native interaction checks, engine support and storage protections before live activation. Do not launch on the personal desktop.

**Deferred upgrade:** After the Mac upgrade, recheck supported Apple Silicon binaries before building from source. The test archive uses Chromium `156.0.8078.149`; coverage of applicable `.159` fixes was not verified. Require a current, verified build before release. Reassess maintained Avalonia packages at each engine update.

Evidence: [engine and binding review](phase-1.md) · [228 focused offline tests passed](offline-verification.md) · [Keychain investigation and static bundle checks](native-storage.md). The offline tests and package checks do not count as native acceptance.

## Phase 1 — Prove native compatibility on Apple Silicon

Objective: verify a maintained Chromium Embedded Framework (CEF) integration before coupling it to the workspace. Files: desktop.nativecheck/, desktop/Cercano.Desktop.csproj, desktop/build-mac-app.sh, new browser build manifest and native check fixtures. Tests: native sandbox, input, rendering, shutdown and process failure checks.

- [x] Verify current Avalonia and .NET versions, upstream CEF security support, binding compatibility, licensing, helper layout and signing requirements. Record versions, sources, notices and verified artifact hashes. Keep binary build output out of Git.
- [x] Build a minimal packaged native window using the same Avalonia startup and packaging conventions as desktop. Use a local synthetic page only. Confirm sandbox enforcement in the actual child processes, certificate validation and absence of public debugging ports.
- [-] Exercise keyboard and composition input, pointer, scrolling, focus return, resize, display scale changes, overlays, tab hide/show, renderer failure, recreation and termination. Record process counts before launch and after teardown.
- [ ] Stop for review if a maintained binding, sandboxed helpers or native integration cannot meet the specification. Do not proceed with an obsolete engine, disabled protection or a substitute engine.
  Execution update (2026-12-30): At the user's request defer live browser and interactive checks. Continue independent headless work in phase order. No browser launches, account switching or Keychain prompts. The local probe prompted for Chromium Safe Storage despite a disposable profile. The isolated test account passed the packaged probe on 2026-12-30 (test revision 7fd29fd78fe8, user-supplied terminal screenshot). Native evidence: the local fixture loaded and the self-signed loopback certificate was rejected (-202). Both launches reported five sandboxed child processes, no listening TCP sockets at sampling time and all observed children exited. Each launch prompted for Keychain access. The user denied both requests (-128); the password store reported encryption unavailable. This does not establish prompt-free isolation or safe persistence. Keep sessions temporary. Reliable shutdown across repeated runs, native interaction and the duplicate ExtensionDropdownHandler warning remain unresolved. Do not connect the native runtime to the workspace, enable links or treat headless results as native evidence until the corresponding checks pass.

## Phase 2 — Add the browser lifecycle to preview tabs

Objective: add a browser surface without changing existing link defaults. Files: desktop/WorkspaceImages.cs, PaneLayout.cs, MainWindow.axaml and code-behind, DesktopApp.cs, new browser runtime and tab types, desktop.tests/ and desktop.windowtests/. Tests: fake runtime lifecycle and real Avalonia pane interactions.

- [~] Test lazy startup, per-chat tab identity, switching, stale callbacks, close during load, crash, retry and shutdown. Verify no browser processes for chats with only documents, images and tool output.
- [~] Integrate the proven runtime behind a testable browser interface. Bind events to the owning conversation, tab and current navigation. Release browser resources on closure and ignore late results.
- [~] Add trusted header controls outside page content for actual origin, session state, control status, takeover, close and error recovery. Do not show a permanent navigation bar. Keep unavailable actions disabled.
- [ ] Verify existing previews, chat draft, text selection, reading position and keyboard focus survive tab changes and a browser failure.

## Phase 3 — Isolate generated HTML and enforce network rules

Objective: run interactive generated pages with only authorized resources. Files: desktop/WorkspaceDocument.cs, WorkspaceMarkdownLinks.cs, new preview resource and request policy types, native browser adapters and sibling tests. Tests: temporary file trees, instrumented network fixtures and native browser requests.

- [~] Define the authorized preview file set from trusted workspace permissions. Reuse containment, no-follow and bounded regular-file reads. Reject undeclared files, traversal, aliases and unsafe types. Do not expose a filesystem root or application bridge.
- [~] Give each generated preview an isolated origin and temporary context. Test local scripts, styles and images with no external traffic. Deny network access before first page load.
- [~] Add explicit grants for exact external origins for this preview session only. Check destinations after redirects and address resolution. Prevent implicit access to local services and private networks. Revoke grants on teardown.
- [ ] Test frames, workers, fetches, sockets, subresources, redirects and cached state against a controlled receiver. Verify denied traffic never reaches it. Test certificate errors, unsafe schemes, pop-ups, downloads, device requests and external launches. Stop if any required path cannot be enforced.

## Phase 4 — Protect website sessions

Objective: isolate website data by conversation and make protected retention optional. Files: new desktop browser session and settings types, desktop/GeneralSettings.cs, existing secure storage integration under source/server/internal/secrets/ and its authorized service boundary as needed, sibling tests. Tests: two chats on one site, restart, clearing, key loss and failed writes.

- [~] Use disposable website contexts by default, separate from generated pages and personal profiles. Verify cookies, local storage, caches and service workers cannot leak across conversations.
- [ ] Verify the existing secure storage can protect conversation-specific keys without exposing them to models or pages. Check protection of all persisted session data, temporary files and crash remnants. If unavailable, keep sessions temporary and explain why.
- [ ] Add explicit retention opt-in and Clear site data. Invalidate active sessions, pending writes and stored material when clearing. Verify restart restores only opted-in protected data and never restores control grants.
- [ ] Inspect synthetic canaries in diagnostics, history, restart drafts and unprotected files. Treat leakage as a blocker. Do not mark persistent sign-in complete until native protection and clearing pass.

## Phase 5 — Route links and generated pages into the pane

Objective: expose safe interactive previews on explicit activation. Files: desktop/WorkspaceMarkdownLinks.cs, MarkdownLinkInteraction.cs, MainWindow.axaml, desktop.tests/MarkdownLinkRoutingTests.cs, desktop.windowtests/MarkdownLinkWindowTests.cs and new browser tests. Tests: real pointer activation in prose and tables, keyboard access, external alternative and failure recovery.

- [~] Update routing tests for the intended default. Open validated HTTPS links in the selected conversation's browser preview. Route authorized HTML through the isolated generated-page path. Preserve document anchors, raster images, tool tabs and Copy link.
- [ ] Provide Open in system browser only on explicit user action for validated web destinations. Keep account authentication flows unchanged. Never navigate on drag, streaming redraw, history replay or stale activation.
- [ ] Verify trusted origin updates across redirects, readable errors, retry and no automatic external fallback. Confirm chat stays usable if Chromium is unavailable.

## Phase 6 — Authorize agent observation and control

Objective: allow an agent to operate the visible tab through the shared authorization boundary. Files: source/proto/agent.proto and generated bindings if needed, source/server/internal/{capabilities,hostsvc,server}/, desktop/AgentSession.cs, ToolPrompt.cs and browser control types. Tests: server authorization, loopback integration, Avalonia takeover and native action cancellation.

- [ ] Verify the available broker and task identity contracts on this branch. Document missing capabilities before extending them. Do not assume native observation grants control or introduce an independent approval channel.
- [~] Bind each grant to trusted ownership, conversation, task, one designated tab, site and live session. Require approval before observation or interaction. Reject viewer requests, forged or stale bindings, concurrent controllers and cross-task reuse.
- [ ] Implement bounded page inspection, navigation, click, type and scroll operations. Exclude credentials and secret fields, arbitrary scripts and browser storage access. Treat page text as untrusted data. Keep credential entry with the user.
- [~] Require fresh approval for site changes and exact confirmation for sensitive actions. Pause uncertain actions for user review. Revalidate the target immediately before dispatch, including after navigation or a pending confirmation.
- [ ] Show control status and Take control outside the page. Test takeover during queued work, cancellation, task end, session loss, closure and restart. Reject stale callbacks and commands after revocation. Verify the same visible tab reflects authorized actions.

## Phase 7 — Verify packaging and urgent security updates

Objective: prove that a complete and matched browser bundle can be installed and replaced safely. Files: desktop/build-mac-app.sh, update-desktop.py, UpdateLaunch.cs, browser manifest, repository .github/workflows/ci.yml and docs/features/desktop/{README,launch}.md. Tests: clean packaged launch, interrupted replacement, version checks and full desktop regression.

- [~] Package the verified runtime, helpers, resources and notices together. Validate integrity, architecture and version compatibility before activation. Ensure missing or mismatched components disable browser use without disabling chat.
- [ ] Launch outside the checkout on Apple Silicon. Repeat native sandbox, isolation, navigation, input, takeover, crash and exit checks. Record any untested platform explicitly.
- [ ] Rehearse an expedited version change with two verified bundles. Interrupt replacement, test recovery and check the installed engine and helper versions. Document advisory monitoring responsibility, urgent release steps and suspension of affected browsing when no safe build is available.
- [ ] Run dotnet test source/clients/desktop.tests -c Release and dotnet test source/clients/desktop.windowtests -c Release from the repository root, plus affected Go service and authorization tests. Keep native checks distinct in the verification record.
- [ ] Document controls, session lifetime, clearing, offline grants, limitations and recovery. Map each specification criterion to evidence or an explicit blocker. Report readiness without publishing or pushing.
