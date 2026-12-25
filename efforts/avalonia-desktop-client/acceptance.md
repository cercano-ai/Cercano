# Desktop acceptance evidence

## Prototype at c26ffa676f9f

2026-12-20, macOS 26.5.2 arm64, .NET 10, Avalonia 11.3.14. Native launch: Core Graphics reported a visible 1440 × 892 window including chrome. The requested content size is 1440 × 860. This does not prove interactive editing or Retina fidelity. Labels request Menlo, Consolas, monospace at 13 by default; composer and prose inherit the system face at 16. Resolved fonts not measured.

Skia headless 1×: all 20 PNGs byte-identical at 1440 × 860. Workspace (default and Daylight), General, Cloud accounts, Routing, Runtime, Local models, MCP, Appearance, Token metrics and Context in both palettes. The source under source/clients/desktop is a study: Program and Transcript use local messages, Navigation groups sample conversations, Preview uses sample files, Settings, InferenceSettings and WorkspaceSettings do not persist agent changes. Neither visual equality nor CheckNavigation proves agent integration.

```sh
set -e
dotnet build source/clients/desktop
out=$(mktemp -d source/clients/desktop/bin/audit.XXXXXX)
app=source/clients/desktop/bin/Debug/net10.0/Cercano.Desktop.dll
dotnet "$app" --render "$out/workspace.png"
dotnet "$app" --render "$out/daylight.png" --daylight
dotnet "$app" --render-settings "$out/settings"
dotnet "$app" --render-settings "$out/settings" --daylight
for ref in docs/features/desktop/*.png docs/features/desktop/settings/*.png; do
  cmp "$ref" "$out/${ref#docs/features/desktop/}"
done
```

## Avalonia 12.2.2 comparison

NuGet stable Desktop, Headless and Themes.Fluent 12.2.2 on .NET 10: clean build and navigation smoke. Same capture commands, count pixels with any RGB channel different, no tolerance or reference replacement. Restored original placeholder contrast via theme resources. Default / Daylight: workspace 2548 / 2550 differing pixels of 1238400 (including symbol spacing), General 99 / 113, Appearance 1 / 2, Context 60 / 60, Token metrics 72 / 72. Other ten settings images match. **Open:** resolve visual drift against original references in production controls; not an exact visual pass.

## Platform branding

Use website/app/icon.svg (the website header mark). Verify macOS Finder and Dock, Windows Explorer and taskbar, Linux launcher and window at small and high-density sizes in installed builds. Pending on all platforms.

Icon build (5d8491ba7bbf): 512 PNG, ten-frame ICO and ICNS generated from the shared SVG. Build clean; repeated all 20 comparisons after embedding. `source/clients/desktop/build-mac-app.sh` built a local framework-dependent arm64 app. plutil accepted Info.plist, the Resources ICNS matched the original, NSWorkspace returned a 1024px icon with orange and cyan regions after Display P3 to sRGB conversion, and NSRunningApplication reported launch complete. Signed distribution, installed Finder/Dock and Windows/Linux shell checks remain open.

## Release gates (not yet run)

Use a disposable agent home, isolated project, non-secret fixture endpoint and second CLI. Record revision, OS/architecture, scale, fonts, agent version, endpoint type, command or actions, expected vs observed result and artifact location for each run. Never capture credentials. Run against the real agent as well as deterministic protocol fixtures.

| Gate | Actions and required result |
|---|---|
| Connection | Launch default locally; attach explicit loopback and remote without spawning. Reject bad authentication and incompatible versions. Drop network during write; reconnect without duplicate request. Quit one client; other continues. |
| Turn | List history, create, stream a real answer with a benign read tool, stop a second long answer, close, reopen and resume. Compare persisted order with CLI. No duplicate tail on backfill or live replay. |
| Images | Send text/image/text with known PNG and retain its digest only. Remove the disposable source, restart both processes, resume. Match original bytes, order, thumbnail and full preview. Test corrupt, oversized, missing and remote-only images without blocking text. |
| Performance | Load short and 10k-row histories. Record realized row counts, allocations, latency and layout work during streaming. Verify bounded realization, stable scroll on prepend and no history-wide per-token parse. |
| Workspace | Switch projects and conversations mid-draft; restore selection, scroll and preview. Resize through pane thresholds. Restart and check agent-specific pins and explicit-open Recents. Verify rename and confirmed deletion on disposable history. |
| Ownership | Start a child; switch, dismiss and reopen while running. Reconnect and compare task cursor, result and recap. Interrupt agent and check interrupted state. Trigger permission and input requests with two clients: only owner can answer once, observer never gains controls. Test denial, stale prompts and notification focus. |
| Settings | Open all nine pages, preserve scroll and draft. Patch one field with concurrent unrelated edit; verify agent read-back and restart indication. Exercise mistralrs, unsupported fields, invalid routes and failed saves. No secret exposure. Round-trip built-ins and custom themes, reject invalid imports without loss. |
| Native | On macOS first, then Windows and Linux: test composition with IME, selection, undo, multiline paste, clipboard images, drag/drop, Enter newline and configured send, file picker, focus, notifications, window restoration, installed icons and high DPI. Record each platform separately. |
| Regression | Run affected Go and desktop suites, live simultaneous CLI session and packaged app smoke. Compare default and Daylight references without replacing originals. |

| Platform | Revision / device | Result / evidence |
|---|---|---|
| macOS | arm64 prototype only | Launch and headless comparison above; interactive checks open |
| Windows | — | Not run |
| Linux | — | Not run |

## Production isolation

For current study captures use `source/clients/desktop.study` and `Cercano.Desktop.Study.dll` instead of the historical project and assembly above. Default study capture matches the upgraded workspace byte-for-byte. `dotnet publish -r osx-arm64 --self-contained false` of desktop: ICNS copied unchanged, no palette.go, hero-tui.png or Avalonia.Headless.dll. Native process started. Production window has no example data; the live design comparison is pending.

Phase 2: `dotnet test source/clients/desktop.tests` passed 10 tests with Kestrel HTTP/2 on loopback. Checked list and dummy-key destination, one write, error redaction, bad addresses, isolation attestation and pinned launcher refusal. No real key or external agent used. Live remote and simultaneous terminal checks are still open.

### Authenticated development selection (macOS arm64)
Built and signed the current generation with publish-dev-generation.py, prepared a private disposable store and used development-launch with credentials disabled. The matching CLI returned a lifecycle list. With CERCANO_TEST_DISPOSABLE_SELECTION pointing at a fresh selection and CERCANO_DISABLE_CREDENTIALS=1, dotnet test source/clients/desktop.tests passed 18/18. The opt-in test consumes a disposable selection: authenticate, await AttachConversation confirmation, list history, dispose transport without release, reattach, list again and explicitly release. A list alone did not enroll the terminal; the server rejected release until attachment was confirmed. This is not simultaneous interactive CLI use, automatic reconnect or streamed transcript rendering.

Phase 2: TranscriptTests on macOS arm64, 10,000 mixed rows: 7 views created; 100 chunks, 100 updates and 100 row measurements, 2,434,440 allocated bytes in 70.7 ms. Both tests passed including anchor and duplicate page checks. Native window integration not measured.

Concurrent process smoke (macOS arm64): used development-launch twice against the same credential-disabled test state. Asserted equal host identities and distinct conversation IDs. Started the matching CLI under a pseudo-terminal; dotnet test source/clients/desktop.tests --no-build with disposable selection passed 20/20, zero skipped. CLI process still alive after desktop release. This does not establish CLI turn completion, takeover or observation of the same conversation, or connectivity from another machine.

Saved chat selection: dotnet test source/clients/desktop.tests passed 45, skipped 1 (opt-in disposable selection). Includes loopback viewport ordering, completion and fallback, and a delayed old read after switching chats. Earlier disposable run passed 20/20 including dummy host credential and incompatible contract rejection. No native chat selection verification yet.

Desktop turn controls: 55 passed, 1 skipped (live pinned) via dotnet test source/clients/desktop.tests. Controlled streams verify switching without cancellation, Stop, no double-submit and no retry on incomplete EOF. Not a live inference test.

### Live local turn (macOS arm64)
`LiveTurnTests.StreamAndResumeLocalReply` passed in 19 s with `CERCANO_DISABLE_CREDENTIALS=1`, `CERCANO_TEST_DISPOSABLE_LOCAL_TURN` pointing to a fresh authenticated selection, private open_only llama_server config and Qwen3 30B A3B Instruct 2507 Q4_K_M. The desktop session received token deltas, produced one assistant row, matched the persisted user and assistant text on resume, then released. Not a graphical Send or process restart test.

### Live image restart
ImageRestartTests.SendOrRecoverAfterRestart passed twice. With credentials disabled, set CERCANO_TEST_IMAGE_SELECTION to a fresh disposable local-only selection; run once to send text/PNG/text after deleting the source. After release and test process exit, stop only that isolated host and launch a fresh selection against the same store. Verify the host identity changed. Set CERCANO_TEST_IMAGE_PREVIOUS to the first conversation ID and CERCANO_TEST_IMAGE_SELECTION to the new selection. Run again. The second process read the old conversation and matched the two strings, media type and exact PNG bytes via ContentJson, no ExportImage. Full second run: 72 passed, 2 other live cases skipped. This checks the service, not thumbnail or preview rendering.

### Read-only terminal viewer
Run desktop with `--observe --dev-host /absolute/path/to/active-selection.json`. Use only your own existing private selection. Viewer validates the retained session without launch delivery or terminal attachment. ObserveReply streams reply text only. An older agent returning Unimplemented before any event uses GetConversationTurns (shortened bodies marked), not Resume. No fallback on denial. Desktop suite: 76 passed, three live cases skipped. Agent TestObserveReplyDispatch and TestParseTerminalBinding passed, as did internal/broker and pkg/proto. Same-chat native two-process verification pending.

### Same-chat terminal reply, macOS arm64
Credential-disabled isolated build e2988db9cf94, llama_server:catalog:qwen3-30b-a3b-instruct-2507-q4_k_m. Start the CLI under a pseudo-terminal with a fresh private --dev-host selection, then desktop --observe --dev-host with that selection. Set CERCANO_TEST_ACTIVE_TERMINAL to this selection and CERCANO_DISABLE_CREDENTIALS=1 for `dotnet test source/clients/desktop.tests --filter FullyQualifiedName~LiveViewerTests`. Once watching, submit `Do not use tools. Reply only with the words: blue maple` in the terminal.

Initial run timed out: foreground final went only to the initiator. Reduced broker test saw route and token, no end marker. Added a payload-free foreground reply boundary after successful delivery. Focused Go viewer and continuation tests passed. Repeat live test passed (16 s): one sealed assistant row, Send/Stop disabled. Stored roles exactly user then assistant, answer `blue maple`. Both processes remained running after test viewer disposal; CLI exited 0 after desktop stopped. Test used a separate desktop view model, not pixel inspection of the native window. Default desktop tests: 76 passed, four live tests skipped. Mid-stream reconnection remains unverified.

### Read-only viewer continuity
On Unavailable after the viewer handshake, retry up to three times with the same in-memory pin and last reply cursor. The agent checks the opaque cercano-viewer-lifetime metadata against the continuous terminal attachment before sending replay. This is a continuity check, not authentication. Missing initial header disables retry. Missing or changed retry header stops viewing.

Focused Go broker and server tests (TestObserveReply, TestStreamToolLoop_AutonomousContinuation, terminal tests) passed, including same-ID reattachment and takeover invalidation. Desktop suite: 80 passed, 4 live skipped. Kestrel exercised the retry and header checks. No live mid-reply outage test in this run.

### Live viewer interruption, macOS arm64
Signed disposable generation 0c16c0e491de, credentials disabled. LiveViewerTests.FollowTerminalReply with CERCANO_TEST_ACTIVE_TERMINAL set to the active disposable CLI selection and CERCANO_TEST_DROP_VIEWER=1 passed (40 s). The loopback relay dropped the test viewer after its first nonempty delta. It accepted a second connection and the view model received one sealed row matching blue maple, with Send and Stop disabled. The terminal and separate native observer remained running. The test did not interrupt the native window or inspect pixels.

### Pinned owner, signed generation 0c16c0e491de
Desktop suite 82 passed, 5 live skipped. Separately, LiveTurnTests passed via WorkspaceViewModel.Send with credentials disabled. Reattached after disposal and checked exactly user then assistant with matching content. LiveCancellationTests passed on another fresh selection: explicit cancellation after a delta returned Cancelled, and one matching prompt was present on reattach. Not evidence of native button presses or server inference teardown.

### Sidebar preferences
Desktop suite 90 passed, 5 opt-in live skipped. Includes device-local navigation persistence and sidebar tests of explicit opens, search preserving drafts, pinned placement and agent isolation. Native appearance, simultaneous writers and project collapse not verified.

Phase 4 rename: dotnet test source/clients/desktop.tests passed 98, skipped 5 live tests. Includes view model and unsupported loopback endpoint; native dialog and real rename not tested.

Phase 4: 14 focused desktop tests passed (TranscriptTests, WorkspaceHistoryTests, PaneLayoutTests). Headless scroll checks cover immediate and delayed restoration, prepend, user override and return to tail. No native scroll check yet.

Phase 4: desktop.tests 126 passed, 5 live skips. desktop.windowtests: production MainWindow under Avalonia Headless with Skia, simulated keyboard and fixture history. Selection after switching, late edit isolation, Enter, offline submit chord and undo passed. Rendered thumbnail and full preview tested separately from restart. Resize check initially saw stale client width (1440 instead of 1050). Native IME, clipboard and live restart through the window remain unverified.

Window follow-up: all 4 desktop.windowtests passed after the headless test requested a platform resize instead of setting Width alone. Checked projects-first and preview collapse, overrides, mounted composer and transcript, and a saved PNG fixture with real rendered pixels in thumbnail and preview. Not a native OS check.

Owner recovery: 128 desktop tests passed (5 live skips), 4 production headless window tests passed. Kestrel interruption after partial output verified owner reattachment without rereading selection or repeating Send. Controlled stop and EOF tests verified failed refresh retains transcript and draft; successful refresh restores Send. Live owner network drop not yet verified.

Exact tool decisions: desktop.tests 133 passed, 5 opt-in skips; desktop.windowtests 4 passed. Loopback tests verify explicit false/true and exact identifiers. Workspace tests cover switching, repeated clicks and legacy prompts. Go race tests passed for Prompt|Permission|PendingDecisions in internal/server and internal/agent. No live native approval click tested.

Ordinary exact decisions: desktop.tests 135 passed, 5 live skips; desktop.windowtests 4 passed. Focused Go race tests (Prompt|Permission|PendingDecisions|Proof) passed in internal/server and internal/agent. Loopback tests check proof forwarding and fail-closed handling. Not a native live approval test.

Task tabs: desktop.tests 150 passed, five live skipped; desktop.windowtests four passed. WorkspaceTaskTests uses a controlled feed to check hidden progress, cursor replay, interrupted status, feed loss, stale tabs and draft retention. Not live task execution.

Saved task message view: 154 desktop tests passed, five opt-in live skips. Four window tests passed after creating the child transcript only when needed. Focused Go TaskMessage|TaskSubscription tests passed in internal/conversation and internal/server. Covers filtered structured blocks, task membership, prepared gRPC and late responses. No native task run.

### Production settings navigation and recaps

`dotnet test source/clients/desktop.tests`: 174 passed, 5 opt-in live tests skipped. `dotnet test source/clients/desktop.windowtests`: 6 passed, including shortcut/Escape with the same editor and draft, Back, period selection retention and cancellation on page switch. Headless only; not native keyboard or screenshot parity. Focused GetTaskMessages, RecentTaskMessages, FilterTaskMessage and ResumePreAuthTimeoutMatrix passed; full Go run not green (inventory uncertainty on macOS and server timeout). The inventory check also failed intermittently in isolation.

General settings: desktop build clean; dotnet test desktop.tests 192 passed, 5 live skipped; desktop.windowtests 9 passed including fake agent cancellation, review, confirmation, stale mode refusal and read-back. No live configuration changes or native verification.

Cloud accounts: 200 desktop tests passed (5 live skipped), 13 headless window tests passed. Fixture-only automatic open once after starting ChatGPT or Claude login, manual Claude link and paste, cancellation, and invalid URL rejection. No external browser, credentials or real account changes tested.

Account inventory: 206 desktop tests passed, 5 live skipped. All 13 window tests passed after a non-incremental rebuild (previous window-test assembly differed and lacked compiled MainWindow XAML). Checked active account display and duplicate name refusal.

Cloud activation and removal: 218 desktop tests passed, 5 live skipped, 14 headless window tests passed. Both activation flags tested on both login streams. Account removal tests cover cancellation, stale and repeated confirmation, and uncertain results. Fixture only; no real account changes.

Appearance: desktop.windowtests 15 passed; desktop.tests 218 passed, 5 skipped. Headless window checked six background colors, invalid preferences fallback, draft preservation and second-window reload of Daylight, 21 DIP font and button-only send. Not a native relaunch or full visual comparison.

Custom theme import: 221 desktop tests passed, 5 live skipped; 16 headless window tests passed. Isolated same-name replacement and restart of a window verified. Native picker not exercised.

One-click shared theme deletion: isolated headless window verified file removal, picker reset, persisted cr4k3r_j4x and disabled built-in deletion. 17 window and 224 desktop tests passed; 5 live skipped.

Theme edit and Save As: generator --check, 239 desktop tests passed (5 live skips), 18 headless window tests passed, including clone, preview and save to isolated YAML. No native relaunch check.

Runtime: seven fixture checks passed. 18 headless window tests passed. Desktop suite had one cancellation failure in CloudLoginSessionTests, passed alone and on full repeat (246 passed, 5 live skipped). No live change or restart.

Desktop workflow: YAML parsed. Release commands run locally on macOS arm64: generated role check passed, 246 desktop and 18 window tests passed, five live skipped. No hosted run, Windows or Linux native session.

Image path paste: Release desktop.tests 259 passed / 5 live skipped; desktop.windowtests 19 passed. Headless clipboard test exercised mixed literal text, two quoted paths, source deletion, marker removal, rendered thumbnail source, preview action and ordered Send to a fixture. Native clipboard not verified.

Direct bitmap paste: headless clipboard test checks PNG color and isolation across chat switches. Not a test of the macOS system clipboard.

Native macOS arm64 clipboard: `dotnet run -c Release --project source/clients/desktop.nativecheck -- --replace-system-clipboard` passed. Explicit opt-in replaces the system clipboard. Native editor Paste and preview command produced visible image controls with 192×80 and 384×160 sources, each blue at center. Not physical Cmd+V, screen capture, or agent submission.

Release suites: 262 desktop passed (5 live skipped), 21 window passed. Headless file selection checked delayed response across chat switch, caret insertion and exact bytes; local file tests checked mixed rejection, special characters, 16/17 boundary. Native picker and drag gestures untested.

MCP create-only: Release desktop 266 passed (5 live skipped), 22 headless window passed. Loopback covers exact create request, duplicate, unsupported without legacy retry and list projection. Headless review covers cancel, stale command, repeat click and duplicate. Focused go test -race passed for internal/mcp_host and internal/server (ManagerCreate and CreateMcpServer). Isolated fixtures, not native process setup.

Guarded MCP removal and restart: Release desktop 274 passed, 5 live skipped; 23 headless window tests passed. Focused Go race tests passed for Registration|ManagerCreate|CreateMcpServer in internal/mcp_host and internal/server. Isolated fixtures only. No live server removed or restarted.

Routing and Local models: Release desktop 282 passed, 5 opt-in live skipped; Release headless windows 31 passed after correcting model list recycling (null template row). Focused server race tests passed for CompareAndUpdateRouting, RoutingSettingsAtomicPresence and DestinationRedirectSettingsAtomicity. Loopback routing reads GetCloudProviders and verifies guarded writes; model list used fixtures, not a live catalog.

### Native verification scope — macOS only for now

Windows and Linux deferred by user, unverified. macOS 26.5.2 arm64, application revision 031c9c2b6: `build-mac-app.sh` produced a framework-dependent app with valid plist, matching ICNS and executable discovery helper. Launched the packaged executable with credentials disabled and an intentionally absent explicit host selection. AppKit reported launch complete and Core Graphics reported a visible 1440 × 860 window. Offline startup only.

`dotnet run --project source/clients/desktop.nativecheck -- --layout` passed on the native Mac backend without clipboard access or discovery. At widths 1050 / 820 / 1200, Projects and Preview visibility was off/on, off/off and on/on. The same editor retained multiline text and selection 2–7. Programmatic resize does not verify physical keyboard input, input method composition, native picker or Finder drop gestures.

Native Mac keyboard: `dotnet run --project source/clients/desktop.nativecheck -- --keyboard` waits for Command-comma and then Escape (15 seconds total). Tested the built executable with Core Graphics events targeted only to that process. Settings opened, then closed with the same editor and multiline draft. No physical keyboard or composition tested.

Deferred by user: further Mac keyboard checks, including physical input and whether Command-Enter leaves unfinished input-method composition unsent. Unverified, not a pass.

Production offline comparison: `CERCANO_CAPTURE_VISUALS=1 dotnet test source/clients/desktop.windowtests --filter FullyQualifiedName~VisualCaptureTests` then `python3 source/clients/desktop.windowtests/compare_visuals.py` (Pillow). 20 captures at 1440×860. All differ: workspace 319068/319150 RGB pixels, settings 282489–464459. Offline content differs by design, but General also lacks the study navigation structure. Not a visual pass. Release TranscriptTests passed 2/2 including 10k rows.

Settings navigation: 17 focused Release window tests passed with captures enabled. General sidebar region x=0..265, y=50..709, default / Daylight RGB differences fell from 66812 / 66851 to 374 / 369. Full General still differs by 386121 / 386286 pixels. References unchanged.

Shared runtime footer: Release build clean. Desktop 283 passed / 5 skipped; headless windows 32 passed / 1 skipped. RuntimeFeedTests used isolated loopback, checked empty runtime selector, streamed mistralrs ready and exact read-only call inventory. Not a live runtime switch.

LiveToolTests.ReadFileAndResumeAnswer passed in Release (72 s), disposable credential-disabled open_only llama_server selection via CERCANO_TEST_DISPOSABLE_TOOL_TURN. Workspace Send showed a completed read tool row and a completed answer with a random file value absent from the prompt. Same-session history returned that value in the last assistant turn. No native interaction or restart in this check.

Owned model changes: Go race tests for OwnedSessionModel, SessionModel, ObserveReply and TerminalPreparedBinding passed twice. Authenticated in-memory gRPC and prepared SQLite fixture: unauthenticated, unattached and stale bindings refused; takeover during resolution preserved the first route, old set/tier/clear denied, new terminal cleared it. No external provider contacted.

Release after picker integration: desktop.tests 299 passed, 6 skipped; desktop.windowtests 32 passed, 1 skipped. Full Go internal/server, internal/chatroute and pkg/proto passed. No live account change or native picker interaction tested.

Individual task stop: Release desktop 317 passed / 6 skipped, window 32 passed / 1 skipped. Go internal/server, internal/taskrun, pkg/proto and internal/mcp passed. Focused stop and subscription race checks passed three runs. The prepared server used two controlled tasks to check wrong child, observer, duplicate, takeover and sibling isolation. No live user task or native confirmation was exercised.

Native macOS composition: deferred by user request. Unconfirmed text with the send shortcut remains unverified. No keyboard settings changed.

Local model tiers: Release desktop 334 passed, 6 skipped. Release headless window tests with CERCANO_CAPTURE_VISUALS=1: 37 passed. Tier edits used fixtures only; no live configuration writes. Native composition remains deferred.

Native image restart — macOS arm64, Release desktop.nativecheck, signed generation 69e8fc759ff0, isolated open_only llama_server, credentials disabled. Run --send-image SELECTION NEW_PNG_PATH with a fresh owner, then verify source removal, restart the host on the same store and check changed host identity. Run --recover-image NEW_SELECTION ORIGINAL_CHAT_ID in a new process. Passed: production MainWindow composer attachment at caret, Send, exact text / PNG bytes / text on reopening, visible thumbnail 192x80 and preview 384x160, blue center pixel in both bitmaps. Programmatic file selection and click event, not physical gestures or a screen capture.

Approval alerts: Release desktop 335 passed / 6 skipped, windows 37 passed / 1 skipped. Tested simulated permission refusal, opt-in persistence, inactive-window delivery, opt-out and returning to a hidden approval. Mac bundle built, plist OK and nm verified both native functions. No actual OS permission request or banner test.

Runtime status recovery: Release RuntimeFeedTests 3/3 passed on loopback. First SubscribeEvents Unavailable now prompts a second snapshot and live update, without writes. PermissionDenied stops after one subscription. Not a test of physical transport replacement.

Turn sign-in: Release suites 350 desktop and 39 window passes, 6 and 1 skips respectively. Final focused TurnAuth service run 16 passed. Simulated challenges and loopback only; no real sign-in.

MainWindowTests: 3 Release cases passed, including a missing image alongside literal placeholder text. No native picker interaction in this check.

Project controls and recap: Release desktop 358 passed, 6 skipped; window 41 passed, 1 skipped. Not a full visual pass.

Find in chat: Release desktop 358 passed / 6 skipped; headless windows 45 passed / 1 skipped. Includes offscreen search beyond 10,000 rows, Unicode, wrapped navigation, streaming, scope and draft preservation. No native search check.

Dense Find and Jump to latest: 48 Release headless window tests passed, one skipped. Two rows with 100,001 matches support wrapping and crossing rows. Jump resumes following for the displayed transcript only.

Desktop Help: Release window suite 51 passed, one skipped. Help, Find and Settings use shared shortcut definitions. No native F1 test.

Project context: Release desktop 358 passed / 6 skipped; window 53 passed / 1 skipped. Injected stream tests verify offline /context, UTF-8 text, no transcript row, dismissal and picker cancellation. Native file selection not exercised.

Masked key entry: Release desktop 361 passed / 6 skipped; window 57 passed / 1 skipped. Dummy keys only. Tested cancellation, single submission and sanitized failure. No live account changes.

Model transfers: Release desktop 371 passed / 6 skipped, window 58 passed / 1 skipped. Fixture tests only. Checked cancellation, invalidated and repeated confirmation, and refreshed inventory. No real model files removed.

Runtime installer: Release desktop 390 passed, 6 skipped; windows (headless) 59 passed, 1 skipped. Loopback installer stream and simulated UI only; cancellation, stale confirmation, duplicate clicks, pinned refusal and independent readiness covered. No software installed.

Ollama address: Release desktop 390 passed / 6 skipped; headless windows 73 passed / 1 skipped. Fixture confirmation, sparse update and readback, stale and repeated clicks, pinned refusal, hidden saved credentials, and plain origin validation. No real destination changed.

Sidebar: production captures vs study at (0,50,266,136) differ by 501 pixels per theme, confined to New chat label. Search matches in this region. Release window tests 73 passed, 1 skipped. Not a full visual pass.

Installed lookup: focused Go CLI, launcher and agentclient tests passed. Release helper with isolated PATH selected a symlinked test binary and refused missing binary and fixture selection. Loopback desktop accepted a session path and checked authentication and attachment. Release desktop 391 passed/6 skipped, window 73 passed/1 skipped. No real installed state used.

2026-12-21 macOS arm64 installed-entry smoke: ran the packaged executable directly without a selector, using an isolated HOME, prepared fresh database, private runtime-root record, disabled credentials, and PATH symlink to a real source build staged as Cellar/cercano-agent/1.0/bin/cercano. One selection appeared, AppKit reported finished launch, and lsof showed both ends of the desktop/agent loopback connection. AppKit termination left the single ownership row `released`. No prompt sent. Agent also opened an outbound TCP/443 connection (purpose not verified). After SIGTERM to the test host, its model-host survived 20 seconds; stopped that worker separately, checked process absence and removed test state. Not Finder PATH discovery, a Homebrew installation, or proof of automatic worker shutdown.

Llama-server settings (2026-12-21): Release desktop 396 passed / 6 skipped, window 80 passed / 1 skipped including seven settings cases (old/pinned, stale or unrelated edit, failed or mismatched save, both fields). Go pkg/config, pkg/proto and internal/localruntime/llamaserver passed. TestProcessCloseInstalledCallbacks failed in the first internal/server run; isolated repeat and full package repeat passed. No real runtime settings changed or model restarted.

Work directory (2026-12-21): loopback request reproduced empty WorkDir before fix. Release desktop 396 passed / 6 skipped and windows 80 passed / 1 skipped after fix, including default folder on wire, viewport override normalization, late page and new-chat isolation. Not a Finder or remote file operation check.

Development mode (2026-12-21): CLI internal/slash and server cmd/desktop-launch passed. Release desktop 398 passed / 6 skipped, windows 80 passed / 1 skipped. Both aliases exercised via the real helper with temporary repo markers and fake turn service; invalid explicit path did not send.

Pinned New chat: Release desktop 404 passed / 6 skipped, windows 80 passed / 1 skipped. Loopback acquisition and release, rejected responses, view-model replacement, repeated clicks and per-chat draft checks. No real user session acquired. Native close during pending acquisition not exercised.

Resume chat: Release desktop 427 passed / 6 skipped, headless windows 84 passed / 1 skipped. Loopback only: ordinary reopen, contained recovery, declined/invalid offers, changed publication, ambiguous confirmation, isolation and result rejection. Window tests exercise warning and Y vs N/Escape/Enter; workspace tests cover duplicate actions, cancel, successful replacement and draft preservation. No live host termination or native interaction tested.

Same-host takeover: Release desktop 432 passed / 6 skipped, headless windows 88 passed / 1 skipped. Five loopback cases check consent, decline, changed controller, unrelated conflicts and lost publication. Four dialog cases check Y versus N, Escape and Enter. No live client displaced.

Previous desktop client: simulated attachment PermissionDenied after successful history load. The chat reports lost control, disables Send and retains the draft. Release desktop 433 passed / 6 skipped, windows 88 passed / 1 skipped. Go Takeover|ObserveReply|TerminalPrepared passed in internal/broker, internal/server and pkg/agentclient.

Context editor: Release desktop 446 passed / 6 skipped; windows 92 passed / 1 skipped. Loopback and in-memory tests only. Checked confirmation, cancellation, duplicate clicks, missing IDs and unchanged history after reported success. No real chat modified.

Processing setup: Release desktop 446 passed / 6 skipped; headless windows 101 passed / 1 skipped. Fixtures checked all four sparse mode changes, cancel, stale review, duplicate confirmation, pinned restrictions and /setup without sending. No real settings changed.

Slash commands and service calls (2026-12-22, macOS arm64, .NET 10, Release):
- `desktop.tests`: 609 passed / 6 opt-in live skipped. `desktop.windowtests`: 116 passed / 1 skipped. Theme-role check passed.
- `SlashCommandTests` (135 cases): every routed name and alias in three spellings, plus an unknown name and a path-like line, made zero `SendAsync` calls, added no transcript row and no chat, and never repeated the argument in the status line. Old-branch variants (`/C`, `/context extra`, `/D x`) are also not sent. A plain message is still sent once.
- `SlashCommandWindowTests` (15 headless cases, fixture session): `/help`, `/search`, nine Settings routes, `/rename`, `/history` in a wide and an auto-collapsed window, an unknown command, and `/quit` (one `Closing` event). The General-page routes read the approval mode and made no approval write.
- `ToolDetailSessionTests` and `ContextMaintenanceSessionTests` (28 loopback cases): wire fields, limits, single request without retry, refusal before any request for viewers and a wrong pinned chat, cancellation, and no forwarding of server error text.
- Not checked: typed commands in the native window with a physical keyboard, any live agent, and any real chat. The new service calls have no controls, so no user path uses them.
- Process note: one new test had no cancellation and stalled the test host twice. The test was corrected; production code did not change. Later runs use a hang limit.

Context maintenance controls (2026-12-22, macOS arm64, Release): `desktop.tests` 612 passed / 6 skipped; `desktop.windowtests` 129 passed / 1 skipped. Thirteen headless cases with a fixture session checked the state line, one call with the right mode for each button, disabled buttons and Cancel during a pending rebuild, no second call on repeated clicks, fixed refusal text without the agent detail, typed `/compact` (one incremental call, no message sent), absence of the controls for a session without the calls, and cancellation on page change. No live agent and no real chat was used; native interaction was not checked.

Late parity slices (2026-12-24, macOS arm64, .NET 10, Release): plan mode, next-prompt suggestion, tool-call detail and the rollover offer landed in four checkpoints. `desktop.tests` 687 passed / 6 skipped; `desktop.windowtests` 138 passed / 1 skipped; `git diff --check` clean after each. Loopback and fixture sessions only: typed-command routing, profile state and events, suggestion fetch/accept, lazy GetToolCall fetch with caching and stale-result drops, and rollover accept/decline/pinned-dismiss single-use semantics. No live agent turn, native window interaction or physical keyboard was exercised for these slices.

**Export slice (2026-12-24, macOS arm64, .NET 10, Release):** `dotnet test source/clients/desktop.tests -c Release` → 705 passed / 6 skipped / 0 failed (exit 0); `dotnet test source/clients/desktop.windowtests -c Release` → 138 passed / 1 skipped / 0 failed (exit 0); `git diff --check` clean. New `ExportSessionTests.cs` (11 in-file Kestrel loopback tests: happy path unary + streaming with deadline assertion, refusal-before-RPC, no-retry on error and cancellation, malformed-stream fixed messages, no server error text surfaced). Only permitted existing-test changes: the two `SlashCommandTests.cs` route-table rows (export/traj) and `DesktopHelp.cs` text. No live agent, native picker interaction, or real file export exercised.

**Tools slice (2026-12-24, macOS arm64, .NET 10, Release):** `dotnet test source/clients/desktop.tests -c Release` → 725 passed / 6 skipped / 0 failed (exit 0); `dotnet test source/clients/desktop.windowtests -c Release` → 138 passed / 1 skipped / 0 failed (exit 0); `git diff --check` clean. New `ToolListSessionTests.cs` (20 in-file Kestrel loopback tests: wire fields and deadlines, refusals before RPC, permission-gating cases including bypass, no-retry, cancellation, coexistence refusal, fixed failure rendering, truncation marker, no server error text surfaced). Only permitted existing-test changes: the two `SlashCommandTests.cs` route-table rows (tools/tool) and `DesktopHelp.cs` text. No live agent or native interaction exercised.

**Runtime process controls slice (2026-12-24, macOS arm64, .NET 10, Release):** `dotnet test source/clients/desktop.tests -c Release` → 749 passed / 6 skipped / 0 failed (exit 0); `dotnet test source/clients/desktop.windowtests -c Release` → 138 passed / 1 skipped / 0 failed (exit 0); `git diff --check` clean. New `RuntimeControlSessionTests.cs` (24 in-file Kestrel loopback tests: exact wire fields and CLI-mirroring deadlines, refusal-before-RPC, no-retry, cancellation, fixed failure messages, explicit no-server-text checks). No existing assertions changed. Window tests not extended: controls are gated on `IRuntimeControlSession`, which the shared windowtest fixture does not implement; headless coverage would require a six-method fake plus status-snapshot flow — reported as skipped rather than force-fit. No live agent or native interaction exercised.

**Cloud activation slice (2026-12-24, macOS arm64, .NET 10, Release):** `dotnet test source/clients/desktop.tests -c Release` → 759 passed / 6 skipped / 0 failed (exit 0); `dotnet test source/clients/desktop.windowtests -c Release` → 141 passed / 1 skipped / 0 failed (exit 0); `git diff --check` clean. New `CloudActivationSessionTests.cs` (10 Kestrel loopback tests: exact wire path and request, 5s deadline assertion, response Ok/Error theory, deadline expiry, cancellation, refusal-before-RPC with zero calls). Three new window tests on the extended `CloudAccountTests` fixture (activation moves the Active marker without a prompt, active accounts offer no control, fixed failure status + reload, no raw agent text); the fixture extension is additive and pre-existing tests are unchanged. No live agent or native interaction exercised.

**Agent restart slice (2026-12-24, macOS arm64, .NET 10, Release):** `dotnet test source/clients/desktop.tests -c Release` → 779 passed / 6 skipped / 0 failed (exit 0); `dotnet test source/clients/desktop.windowtests -c Release` → 141 passed / 1 skipped / 0 failed (exit 0); `git diff --check` clean. New `RestartAgentSessionTests.cs` (Kestrel loopback: exact wire path/fields, 2s deadline, response-mapping theory, error/cancellation/no-retry, viewer refusal with zero requests). SlashCommandTests route rows for restart-agent/bounce updated (only permitted existing-test change) plus new view-model tests (pinned refusal, viewer refusal, reason passthrough/default, local-command behavior). DesktopHelp updated. No window tests added: the feature surfaces only through Status and help text (reported, not skipped silently). No live shutdown executed.

**Context usage auto-refresh (2026-12-24, macOS arm64, .NET 10, Release):** Fixed the documented gap where the Settings → Context usage report did not re-read after a context maintenance action. `ContextMaintenance` now raises `ActionCompleted` after a successful action; the Context page re-runs the usage refresh (without resetting the maintenance control) so the report reflects the post-action context. Failed actions do not trigger a re-read. `dotnet test source/clients/desktop.windowtests -c Release` → 142 passed / 1 skipped / 0 failed (exit 0, +1 new test covering success re-read and failure no-re-read); `dotnet test source/clients/desktop.tests -c Release` → 779 passed / 6 skipped / 0 failed (exit 0); `git diff --check` clean.

**Cloud model catalog slice (2026-12-24, macOS arm64, .NET 10, Release):** `dotnet test source/clients/desktop.tests -c Release` → 785 passed / 6 skipped / 0 failed (exit 0); `dotnet test source/clients/desktop.windowtests -c Release` → 144 passed / 1 skipped / 0 failed (exit 0); `git diff --check` clean. New `CloudModelCatalogSessionTests.cs` (6 Kestrel loopback tests: wire path/request, 12s deadline, mapping, error-field and RPC-error fixed failures with no raw text, cancellation, viewer/blank refusals). Two new window tests on the additively extended `CloudAccountTests` fixture (catalog listing renders; fixed failure status + retry with no raw agent text). No existing assertions changed. No live agent or native interaction exercised.

**Release-verification status (2026-12-24):** Native interactive checks are recorded for macOS only (packaged launch, layout, synthetic keyboard, clipboard bitmap paste, image preview; physical keyboard and IME composition unverified — only the U.S. keyboard layout is enabled, composition deferred by user request). Windows: Parallels VMs exist on this host in a suspended state (Windows 11 and packaging fixtures); they were not started, and Windows interactive verification remains pending. Linux: no VM or host is available on this machine; Linux verification remains pending. Offline visual comparison of the 20 reference captures is recorded and is not a visual pass — production screens render live data where the study renders fixtures, so content differs by design; the study references are the approved baseline and were not replaced. All 96 Agent RPCs now have desktop call sites or a recorded classification (wired, terminal-only via settings pages, internal/fixture-only, or deferred with rationale); the last Class-A gaps (export, tools, runtime controls, cloud activation, cloud model catalog, agent restart) were implemented and verified this run.

**Transcript Markdown (2026-12-24):** Release: desktop.tests 808 passed / 6 skipped (23 new parser tests); windowtests 150 passed / 2 skipped (6 new headless rendering tests; the second skip is the opt-in live test). Live evidence: `LiveMarkdownTests.AssistantMarkdownRendersFromALiveStreamingReply` passed against the running local model — a fresh conversation was acquired on the live host (no existing chat modified), a streaming reply rendered with a bold heading, monospace inline code, bold strong text, and bullet items, and the conversation was released. Three existing window tests were extended, not weakened: `MainWindowTests`, `FindInChatTests`, and `ToolDetailWindowTests` text-reading helpers now concatenate inline runs when a block renders Markdown (the assertions' targets and strings are unchanged). One product regression found and fixed during the pass: the template briefly added the flat body to user rows with saved blocks.

**Design-difference triage (2026-12-24):** All 20 offline captures were re-taken headlessly (1440×860, both palettes) and compared against the study references; differences classified per the run brief. Fixed defects this pass: assistant Markdown prose typography (the study's Glamour-styled headings/strong/emphasis/code/links/lists/quotes/rules now render in live replies — the largest visual gap), heading weight, and a regression where user rows with saved blocks briefly gained a flat body. Content-by-design (recorded, not fixed): fixture chats, the sample CERCANO wordmark hero message, hero-tui.png preview, recap sample text, and footer runtime status all render live or empty in production where the study shows fixtures — whole-window pixel counts (≈211k–402k per settings page, ≈315k workspace) are dominated by these. Rendering-level (recorded): the `＋` glyph in the New chat button renders thinner under the current Avalonia text stack (strings identical to the study's `＋  New chat`; 501 px per theme), and header/composer residuals (≈4k/≈12k px) are antialiasing of matching strings and the absent recap line in the no-selection capture. Chrome regions verified visually identical in structure: header (Projects/Main/Preview), sidebar rails, composer, footer, and the restored settings navigation. The approved reference PNGs were not modified.

**Design pass — chrome fidelity (2026-12-24):** A true apples-to-apples comparison replaced the earlier empty-workspace triage: a new opt-in capture (CaptureWorkspaceWithStudyShapedChats) loads study-shaped fixture chats (groups, pins, recents, recaps, a Markdown transcript) and was compared region-by-region against docs/features/desktop. Fixes landed: (1) sidebar chat rows render the study's vector pin icon (Gold when pinned, Pin gray otherwise; tooltips and automation names intact) instead of a text "pin" button; (2) section headers (PINNED/PROJECTS/RECENTS) are muted 11px with study margins instead of gold 13px; (3) the selected chat row gains the study's Selected background with Strong ink, and selection changes now refresh the sidebar; (4) project group headers use the study's inline chevron label in Gold; (5) row spacing tightened to the study's rhythm (ListBoxItem padding removed, 5px row gaps); (6) the sidebar Settings button renders the study's sliders icon + Strong label on a transparent button; (7) the Projects/Preview pane toggles moved from the tab strip into the header as icon buttons (Gold when shown, Muted when hidden), leaving the tab strip with chat tabs only as in the study; (8) the header Help button is now a quiet transparent text button; (9) the composer matches the study: 2px Lime bottom border on the Surface box, "+ Image" cyan action at left, and "Send  ⌘↵"/"Send  Ctrl ↵" gold-on-deep at right. Verification: desktop.tests 808 passed / 6 skipped, windowtests 150 passed / 3 skipped (both exit 0; the third skip is the new opt-in fixture capture), git diff --check clean, and visual crop comparison of the sidebar and header against the study reference. Remaining recorded gaps: no per-group "+" new-chat icon (needs per-project new-chat semantics production does not have), no sidebar popout mode (study has a second header icon for it), chat rows keep the functional "…" overflow menu the study lacks, and the Send label uses the platform default rather than the configured send gesture.
