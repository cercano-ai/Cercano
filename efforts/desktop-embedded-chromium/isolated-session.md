# Isolated Mac session — patched probe passed the automated checks

## Native results, 2026-12-30

The user ran the patched probe under the test account and reported no Keychain prompts. The terminal screenshot shows three runs, each with a dedicated in-memory browser context, five sandboxed children, no listening TCP sockets detected and zero test processes before and after. Chromium rejected the self-signed loopback certificate (-202) as expected. The class check passed. Both Avalonia and Chromium Save dialogs returned cancellation, and focus returned to the browser. The interactive screenshot shows typed text and a checked box.

This is evidence for the standalone probe only. The screenshots do not establish filter switching, composition, scrolling, resizing, display scaling, renderer recovery, encryption availability or production integration. The sections below describe the setup and earlier stock-build failure.

## Local Avalonia fix (2026-12-30)

The approved source-only test patch renames the five code references in StorageProvider.mm to AVNExtensionDropdownHandler. Both the official arm64 library and an unmodified local build exported the same 505 names. Only the class and metaclass names changed after the patch. The new test package passed signature, bundle and class checks. The stock package still fails. Neither a live test nor release use is approved by these results.

To reproduce, start in `source/clients/desktop.nativecheck/cef`. Set `src` to a fresh extracted Avalonia commit `544998eebf83ef4682b3201b40118a5554f9a69d` and `cef` to the verified extracted test framework with helpers already built. Use absolute paths. Run the header generator from outside the Avalonia tree with .NET 10.0.203, as the full Avalonia repo pins .NET 11.

```sh
patch -d "$src" -p1 < avalonia-dialog.patch
dotnet build "$src/native/Avalonia.Native/Avalonia.Native.macOS.proj" -t:GenerateMicroComItems -p:RestoreSources=https://api.nuget.org/v3/index.json
xcodebuild -quiet -project "$src/native/Avalonia.Native/src/OSX/Avalonia.Native.OSX.xcodeproj" -configuration Release ARCHS=arm64 CODE_SIGNING_ALLOWED=NO CONFIGURATION_BUILD_DIR="$src/patched"
bash package.sh "$cef" "$src/patched"
```

Avalonia merged [pull request 23403](https://github.com/AvaloniaUI/Avalonia/pull/23403) into `main` on 2026-12-31 (`213e7a9b9de7`). It uses the same `AVNExtensionDropdownHandler` rename as the local test patch. The pull request has no release milestone. When a compatible official package includes the fix, rebuild the probe without the local patch. Repeat the bundle and duplicate-class checks, then verify both Save dialogs and focus return in the isolated account before retiring the patch. The earlier results apply to the locally patched probe only.

The refreshed `sh /tmp/cef` shortcut targets `/Users/Shared/CercanoCheck.yyT4eV/run.command` on the test Mac only. The pre-loop test failed immediately in probe_start_view. A separate Avalonia-only test with the same ProbeView and patched Mac library measured a 720 × 440 arranged pane but a 0 × 0 NSView after UpdateLayout. Running queued dispatcher jobs brought the NSView to 720 × 440 before the loop. Both timer ticks then ran. This build includes that change and passed static verification. Live Chromium results are pending.

Earlier startup-order test: The previous run created the browser at 354 ms and returned from the first pump at 459 ms. No next timer tick appeared before the 35-second timeout. The sample identified frameworks, not a specific blocking call. The new diagnostic starts Chromium before entering the dispatcher loop, after checking that the pane is ready. It passed static checks only. The first certificate-signed test reported Keychain cancellation (-128) and no renderer within 12 seconds. The diagnostic build adds elapsed times for initialization, creation and shutdown without changing the timeouts or storage settings. The previous ad hoc child-view build timed out after a denied Keychain request. The new host passed the previous certificate-signed copy's designated requirement and static checks, not live testing. For repeat local builds set `CEF_CHECK_SIGN_ID` to the same certificate's 40-hex fingerprint before running `package.sh`. An unset variable selects ad hoc signing for static work only. The previous signed diagnostic accepted the request at 322 ms, logged Keychain cancellation and did not report browser creation. Both kinds of build had used the same item. The current signed test uses `ai.cercano.desktop.cefcheck.Signed.SafeStorage` / `Cercano Signed CEF Check` instead. It can create a new encrypted test item. No old item was accessed or modified during packaging. The test logs entry and return of the first event loop call and periodic progress while waiting. The signed-only item test showed no prompt or Save dialog. The browser request was accepted at 167 ms, with no first pump entry before the 12-second timeout. The new diagnostic calls the first pump immediately after startup returns and logs the next timer tick. The cause of the timeout is not yet confirmed. The earlier results above apply to the whole-window build. Check that the “Isolated local fixture” header stays visible above the page during resizing. The runner requires one `Pane child attached` message per launch. This is still the isolated test app, not Cercano's production window. In the dedicated account, change the file type in each Save dialog, then click Cancel. Do not save a file. Both cancellations must be recorded. The 90-second limit includes both dialogs. If a Keychain prompt appears, deny it and stop the run. The test-specific storage settings can create an item in the test account.

## Compatibility finding

`otool -arch arm64 -ov` shows two definitions of `ExtensionDropdownHandler` in `__objc_classlist`. [Avalonia 12.2.2](https://github.com/AvaloniaUI/Avalonia/blob/12.2.2/native/Avalonia.Native/src/OSX/StorageProvider.mm) uses `fileTypeLists:` and `fileUTTypeLists:` (32-byte instances); the embedded Chromium library uses `fileExtensionLists:` (24 bytes). File dialogs can select an incompatible class. Symbol listings alone miss the stripped framework. No supported update or flag was found. Prefer an upstream class prefix and a verified package update. A custom native dependency or a separate browser process requires review. Do not suppress the warning or patch signed binaries.

## Build and inspect without running

From `source/clients/desktop.nativecheck/cef`, run `bash build.sh /absolute/path/to/verified-archive.tar.xz`. The archive is for isolated testing only. Use the printed executable path to locate the enclosing `cefsimple.app`. Run `python3 -I class_check.py /absolute/path/to/cefsimple.app`. The 2026-12-30 local assembly passed bundle checks but this compatibility check rejected it. Stop here until both pass. Never run the executable directly.

## Future session, only after clearance

1. Recheck engine support and obtain approval for the isolated test. Stage the matching signed test bundle, `check.py` and `class_check.py` together for the standard test account only. Do not grant access to personal credentials. The revised probe can create a test-specific Keychain item.
2. On the dedicated desktop, from that directory run `python3 -I check.py ./cefsimple.app/Contents/MacOS/cefsimple --input`. Deny any unexpected prompt, interrupt the test and record the item name without secrets. Absence of diagnostics does not prove encryption.
3. Check first and repeat startup, local rendering and rejection of the loopback self-signed certificate. Record sandbox, listener and before/after process counts. Record interactive results separately: use synthetic text, composition, Tab, clicks, scroll, resize across 600 points, focus return and display scaling. Close within 90 seconds. Never enter credentials.
4. This test does not clear the production pane. Actual tab switching, overlays, renderer recovery, network enforcement, clearing, broker and release checks remain separate.

### 2026-12-30 — Native initialization only, current account

With permission for a dedicated test Keychain item, a temporary signed build used the patched Avalonia library and the same child view. It processed queued layout work before initialization. Its native startup function returned immediately after `CefInitialize`, without creating a browser or loading a page. The normal test account restriction is unchanged.

The signature, bundle and duplicate-class checks passed. From child view startup, initialization began at 25 ms and finished at 83 ms. The first message pump and two Avalonia timer callbacks returned. Shutdown finished at 365 ms. Exit status was 0, with no test profile directories or matching processes left. Keychain contents were not inspected. This does not test renderer startup or resolve the earlier stall with a browser attached.

### 2026-12-30 — Restricted local page and browser shutdown

The signed, temporary current-account test accepted only a fixed data page with JavaScript disabled and `default-src 'none'`. The full test still requires the isolated desktop. The window closed and the pane detached, but the retained Mac host still had one child after 100 more message pumps. Releasing the host triggered `OnBeforeClose`. The probe now releases it on detach after stopping observation and requesting close. A timeout reports failure (3) instead of throwing or calling `CefShutdown` with a live browser.

Native verification: one attempt stopped when a sampled child exited during the sandbox check. A later check at 0.8 seconds after exit found a helper that subsequently exited. Sampling live helpers at two seconds and polling for cleanup for up to five seconds gave three consecutive passes. Each loaded the page, checked five sandboxed helpers, received `OnBeforeClose`, exited 0 and left no matching processes or disposable profiles. Cleanup took 0.05, 1.15 and 0.05 seconds. No separate headless run. The full account-restricted bundle and other test modes were not exercised by these runs.

### 2026-12-30 — Closing during creation and loading

Ran `desktop.nativecheck/cef/close_check.py` on the signed restricted copy with the fixed local page, scripts disabled and other navigation blocked. The full probe retains the test-account requirement.

- Creation: the window requested close before the first pump. Chromium created one browser, skipped attachment and closed once. Exit 0.
- Loading: the window requested close between main-frame load start and end. Native close followed load end. This checks a close request during loading, not cancellation of a slow network transfer. Exit 0.
- Timeout: after native closure the test suppressed the managed confirmation. Exit 3. The runner waited for the process group and bundle helpers to exit, then removed the private run directory containing one retained profile.

Each run started and ended with zero matching processes. Three separate runner tests passed (live group, detached helper, unavailable process list). These are not renderer recovery or interaction results.

### Isolated interactive run — 2026-12-31

Three user-supplied terminal screenshots from `sh /tmp/cef` show the class check and automated checks passed. The fixture, certificate and interactive launches each reported five sandboxed children, no TCP listeners at sampling and zero matching processes before and after. The self-signed loopback certificate was rejected (-202), as intended. Both Save dialogs returned cancellation. The browser regained focus, resize events reached 1020 × 666, and the 90-second close completed with managed confirmation.

The user confirmed that the page worked, including opening the file dialog, changing the filter, entering form data and resizing. No Keychain prompt appeared in this run. This does not establish storage encryption. Input composition, scrolling, display scaling, overlays, tab switching and renderer recovery were not individually confirmed. No headless tests were run for this record.

### Renderer recovery prepared — 2026-12-31

The dedicated test account has a separate `--recovery` runner at `/Users/Shared/CercanoRecovery.W5EPU5/run.command`. It requests one deliberate failure on the local fixture through a fixed in-process `Page.crash` call, without a debugging port. A separate retry command must load the distinct recovery page. The runner checks for a new sandboxed renderer, no original renderers remaining, no sampled listeners and clean shutdown. A surviving spare renderer can cause an inconclusive failure. Ordinary modes still reject any renderer termination.

Offline: 19 runner tests passed. A stand-in process exchanged the three commands with process checks mocked. Static: Objective-C++ syntax, managed Release build, signed package, bundle and duplicate-class checks passed. Do not use this test package in the desktop app.

### Recovery attempt — 2026-12-31

The user screenshot shows two initial renderers among five sandboxed children, then ready, one termination and restored. The runner timed out after 12 seconds. It did not report the second process list, so the exact cause remains unconfirmed. No final sandbox, listener or shutdown result is available.

Offline reproduction: the old rule rejected even a new renderer if another original renderer survived. The revised runner reports process sets and requires at least one original renderer to disappear and at least one live renderer after the distinct document loads. A spare can take over. A stand-in passed with process checks mocked.
### Recovery retry — 2026-12-31

The next user screenshot shows zero test processes at startup, one termination, a restored main frame, and renderer 87689 replaced by 87699 while 87688 survived. All five sampled children were sandboxed before and after. The runner reached finish after its listener checks. Close was requested at +1055 ms. The window closed but the runner timed out after 20 seconds without a recorded OnBeforeClose or managed confirmation. Clean teardown remains unverified.

Diagnostic build `/Users/Shared/CercanoRecovery.I6flEQ` logs detach, close counters, event processing and loop exit in recovery mode only. No timeout changes. Signed bundle, duplicate-class check and 34 offline tests passed. The isolated screenshot from `cef-close` shows one close request at +739 ms, window closure, detach returning at tick 1 and pump returns through tick 500. OnBeforeClose count remained zero. The runner timed out at 20 seconds. Event processing did not stop with the window.

The next diagnostic (`cef-view`) samples weak references to the host and browser child at finish and after detach. If a surviving host still owns the child, both and their attachment should remain visible at tick 500. If both disappear, investigate native close processing instead. The DoClose marker delegates to the default handler. No timeout or close policy change. Signed bundle verification, duplicate-class scan and 34 offline tests passed.

The next `sh /tmp/cef` screenshot showed restored content but no verified turnover: 94335 was the only initial renderer and both 94335 and 94353 were present after retry. The runner stopped before finish. An offline regression reproduced this outcome when the page renderer started after the first sample. The runner now samples after ready and before interrupt. All 35 offline tests passed. The isolated copy was updated without changing the shortcut, binary, or turnover requirements. The following isolated run verified renderer replacement (3701 exited, 3720 appeared, 3700 stayed) and restored the page. DoClose ran once, but the host and child remained attached outside the window through tick 500 with creation no longer pending. OnBeforeClose did not run before the 20-second timeout.

The recovery-only test now removes the observed direct browser child from its original host after DoClose if the child is no longer in a window. Offline: 35 tests passed, signed package verified, duplicate-class check clean.

### Isolated recovery and shutdown passed — 2026-12-31

User terminal screenshot (`sh /tmp/cef`): renderer 10849 was replaced by 10859 while 10848 stayed. The main frame reported restored. Five sandboxed children were sampled before and after retry, with no listening TCP sockets detected. After `native-do-close` and window closure, `remove-recovered-child` preceded `OnBeforeClose` and managed confirmation. The loop exited at tick 1 with one close request and one close callback. Test processes: 0 before launch, 0 after shutdown. The runner reported `Recovery checks passed`. This verifies one isolated recovery run, not visual behavior or desktop integration.

### Interactive follow-up prepared — 2026-12-31

`sh /tmp/cef` now targets `/Users/Shared/CercanoInput.00uOW5/run.command` in the isolated account. The signed package, duplicate-class check and staged signature passed; 35 offline recovery tests passed. The user reported that all requested interactions worked: text entry including the accent exercise, scrolling, hiding and restoring the page with its state intact, opening and dismissing the overlay, and resizing with the header visible. The input runner reaches this page only after the initial fixture and certificate checks. The user later confirmed that the final automated checks passed. Resizing was done on one display. A scale change across displays was not tested; it is deferred, not failed. The interactive header now has Hide page / Show page and Overlay controls. Check that the placeholder fully replaces the page, the restored page retains input and scroll position, the flyout appears above the page, and the header remains visible. Log scale changes separately from resizing. Visibility and flyout events alone are not visual evidence. This uses one browser, not multiple tabs.

### Setup before the interactive run — 2026-12-30

The latest signed full test is `/Users/Shared/CercanoCheck.Az5WiI/run.command` on the test Mac. Use this path instead of earlier shortcuts. The package passed static bundle, signature and duplicate-class checks. The dedicated test desktop was not active. No interactive result is recorded for this build. Test only synthetic input, including composition, scrolling, pointer and focus changes, resizing and scaling where available. Cancel both save dialogs. Decline any Keychain prompt. Renderer recovery remains unverified.
