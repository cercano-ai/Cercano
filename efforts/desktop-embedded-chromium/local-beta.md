# Local Apple Silicon Chromium beta — 2026-12-31

Local opt-in only. Chromium 156.0.8078.149 (CEF 156.0.35) has unverified coverage of later security fixes. Do not distribute, sign in, enter sensitive information or use untrusted sites. Stop on unexpected Keychain requests. Recheck the supported engine and official Avalonia package before release.

## Launch

On the build Mac with .NET 10, from Terminal:

```sh
bash "${TMPDIR%/}/cercano-chromium-beta.erMfhY/launch-chromium-beta.sh"
```

This temporary folder can be cleaned by macOS. Read the warning before accepting. The bundle is named `cefsimple.app` for helper discovery; use the launcher for opt-in. Activate an HTTPS transcript link in a test chat. Normal desktop builds use the existing external link behavior.

## Automated evidence

Both `CercanoChromiumBeta=false` and `true` passed 90 desktop tests and 12 headless window tests each (Release, filter `FullyQualifiedName~Browser|FullyQualifiedName~MarkdownLink`). Browser surfaces were simulated. The local package passed deep strict ad hoc signature verification, architecture, native exports, version, helper, resource, notice, patched Avalonia and duplicate class checks. The launcher passed a shell syntax check. No native launch by the agent.

## Native acceptance — first page rendered, 2026-12-31

The first `--browser-check` run froze after link activation. With Chromium initialized before the Mac event loop in the isolated check (`d1bb197213e1`), the user reported success. The screenshot shows Example Domain content in the real Cercano pane, the `example.com` origin, navigation controls and the local beta warning. This confirms rendering in the read-only test conversation. It does not confirm the exact cause of the freeze or test the controls individually.

The normal beta still initializes Chromium on demand. The earlier normal launch reported `desktop-launch: installed session unavailable`. The test conversation bypasses that launcher; normal chat integration remains unverified.

## Remaining checks

Record the beta results here, not from the standalone probe. Check a harmless test link, warning and correct origin; back/forward/reload; tab and chat switches; same-site temporary data isolation with a synthetic marker; explicit external opening; close during load, retry after failure, renderer recovery and helper exit on quit. Do not infer live isolation or successful teardown from static checks. Cross-display scaling remains deferred.
