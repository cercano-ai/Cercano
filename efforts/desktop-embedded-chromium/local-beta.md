# Local Apple Silicon Chromium beta — 2026-12-31

Internal developer beta only, on Apple Silicon (arm64). It is **not approved for distribution**. Chromium 156.0.8078.149 (CEF 156.0.35) may be missing later security fixes; nobody has checked. Do not distribute, sign in, enter sensitive information or use untrusted sites. Stop on unexpected Keychain requests. Recheck the supported engine and official Avalonia package before any release.

## Launch (integrated internal beta)

Launch the desktop app the usual way: run `~/bin/cercano_d`, or use **Rebuild & Relaunch**. No environment variable, separate launcher or opt-in prompt is needed. `build-mac-app.sh` packages the installed Chromium inputs into the app bundle.

Normal desktop authentication settings apply. Regular chats open links in the embedded browser.

## Chromium input cache (for other developers)

`build-mac-app.sh` reads the Chromium/CEF inputs from a per-user cache. It does not download them during the build:

```
$HOME/Library/Application Support/Cercano/ChromiumBeta/
└── 156.0.35/        # CEF version; arm64 inputs only
```

- There is one folder per CEF version. The folder name must match the version the build expects, currently `156.0.35`.
- Only arm64 inputs are supported. Intel Macs are not covered by this beta.
- The cache is outside the repository and is not checked in. Each developer must install the inputs at this path on their own Mac before running `build-mac-app.sh`.
- Moving to a new CEF version means adding a new version folder. Do not overwrite `156.0.35` in place.

## Integrated version — not yet tested

This integrated launch path (`cercano_d` / Rebuild & Relaunch with inputs packaged from the cache) has **not been launched or verified**. None of the evidence below applies to it. All of that evidence comes from the earlier opt-in launcher build. Record results for the integrated version in a new dated section. Do not edit the historical sections below.

---

# Historical evidence — earlier opt-in launcher build (2026-12-31)

The results below are for the earlier opt-in build. It was launched with `bash "${TMPDIR%/}/cercano-chromium-beta.rpdP9S/launch-chromium-beta.sh"` from a temporary folder (bundle named `cefsimple.app`), with `--browser-check` for the isolated sample conversation. That launcher and temporary folder are superseded and may no longer exist.

## Automated evidence

Both `CercanoChromiumBeta=false` and `true` passed 90 desktop tests and 12 headless window tests each (Release, filter `FullyQualifiedName~Browser|FullyQualifiedName~MarkdownLink`). Browser surfaces were simulated. The local package passed deep strict ad hoc signature verification, architecture, native exports, version, helper, resource, notice, patched Avalonia and duplicate class checks. The launcher passed a shell syntax check. These automated checks did not exercise live browsing.

## Native acceptance — first page rendered, 2026-12-31

The first `--browser-check` run froze after link activation. With Chromium initialized before the Mac event loop in the isolated check (`d1bb197213e1`), the user reported success. The screenshot shows Example Domain content in the real Cercano pane, the `example.com` origin, navigation controls and the local beta warning. This confirms rendering in the read-only test conversation. It does not confirm the exact cause of the freeze or test the controls individually.

The earlier normal launch reported `desktop-launch: installed session unavailable`. The new opt-in beta initializes Chromium before the event loop, not on the first click. This can start helpers even before opening a page. The launcher now matches `cercano_d`: select `--dev-host` when a published target exists for default or daylight launches. Eight argument comparisons passed with and without a target. The beta passed 90 unit and 16 headless window tests, including navigation, switching, restoring and closing two simulated browser tabs. The new package passed verification.

## Regular chat browsing — user confirmed, 2026-12-31

The regular beta showed a connection error with `CERCANO_DISABLE_CREDENTIALS=1`. After restarting with normal desktop authentication settings, the user saw their chats, opened Example Domain and Wikipedia from a regular conversation in the embedded browser, and switched between both tabs successfully.

## Remaining checks

These checks are still open and now apply to the integrated version. First confirm that the integrated build launches and renders through `cercano_d` and Rebuild & Relaunch. Record results from the integrated beta, not from the standalone probe or the earlier launcher. Check the warning and correct origin in regular chats; back/forward/reload; switching between conversations; same-site temporary data isolation with a synthetic marker; explicit external opening; close during load, retry after failure, renderer recovery and helper exit on quit. Do not infer live isolation or successful teardown from static checks. Cross-display scaling remains deferred.
