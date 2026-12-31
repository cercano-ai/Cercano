# Local Apple Silicon Chromium beta — 2026-12-31

Local opt-in only. Chromium 156.0.8078.149 (CEF 156.0.35) has unverified coverage of later security fixes. Do not distribute, sign in, enter sensitive information or use untrusted sites. Stop on unexpected Keychain requests. Recheck the supported engine and official Avalonia package before release.

## Launch

On the build Mac with .NET 10, from Terminal:

```sh
bash "${TMPDIR%/}/cercano-chromium-beta.rpdP9S/launch-chromium-beta.sh"
```

This temporary folder can be cleaned by macOS. Read the warning before accepting. The bundle is named `cefsimple.app` for helper discovery; use the launcher for opt-in. For regular chats, use the normal desktop authentication settings. For the isolated sample conversation, append `--browser-check`; the launcher disables credentials in that mode. Normal desktop builds use the existing external link behavior.

## Automated evidence

Both `CercanoChromiumBeta=false` and `true` passed 90 desktop tests and 12 headless window tests each (Release, filter `FullyQualifiedName~Browser|FullyQualifiedName~MarkdownLink`). Browser surfaces were simulated. The local package passed deep strict ad hoc signature verification, architecture, native exports, version, helper, resource, notice, patched Avalonia and duplicate class checks. The launcher passed a shell syntax check. These automated checks did not exercise live browsing.

## Native acceptance — first page rendered, 2026-12-31

The first `--browser-check` run froze after link activation. With Chromium initialized before the Mac event loop in the isolated check (`d1bb197213e1`), the user reported success. The screenshot shows Example Domain content in the real Cercano pane, the `example.com` origin, navigation controls and the local beta warning. This confirms rendering in the read-only test conversation. It does not confirm the exact cause of the freeze or test the controls individually.

The earlier normal launch reported `desktop-launch: installed session unavailable`. The new opt-in beta initializes Chromium before the event loop, not on the first click. This can start helpers even before opening a page. The launcher now matches `cercano_d`: select `--dev-host` when a published target exists for default or daylight launches. Eight argument comparisons passed with and without a target. The beta passed 90 unit and 16 headless window tests, including navigation, switching, restoring and closing two simulated browser tabs. The new package passed verification.

## Regular chat browsing — user confirmed, 2026-12-31

The regular beta showed a connection error with `CERCANO_DISABLE_CREDENTIALS=1`. After restarting with normal desktop authentication settings, the user saw their chats, opened Example Domain and Wikipedia from a regular conversation in the embedded browser, and switched between both tabs successfully.

## Remaining checks

Record the beta results here, not from the standalone probe. Check the warning and correct origin in regular chats; back/forward/reload; switching between conversations; same-site temporary data isolation with a synthetic marker; explicit external opening; close during load, retry after failure, renderer recovery and helper exit on quit. Do not infer live isolation or successful teardown from static checks. Cross-display scaling remains deferred.
