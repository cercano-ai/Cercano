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

## Native acceptance — pending

Record the beta results here, not from the standalone probe. Check a harmless test link, warning and correct origin; back/forward/reload; tab and chat switches; same-site temporary data isolation with a synthetic marker; explicit external opening; close during load, retry after failure, renderer recovery and helper exit on quit. Do not infer live isolation or successful teardown from static checks. Cross-display scaling remains deferred.
