# Apple Silicon compatibility evidence — 2026-12-30

Investigation only. No approved browser runtime or binding. No packaged browser, native checks or headless browser tests yet. No change to desktop link handling.

## Host and application

Darwin arm64, macOS 26.5.2, Xcode 26.6, SDK 26.5, .NET SDK 10.0.203. `source/clients/desktop/Cercano.Desktop.csproj` targets net10.0 with Avalonia.Desktop and Avalonia.Themes.Fluent 12.2.2. `desktop.nativecheck/Program.cs` uses DesktopApp with platform detection and SetupWithoutStarting. `desktop/build-mac-app.sh` publishes a framework-dependent local app with no explicit signing step. This does not establish that a signed helper bundle will work.

## Candidate archive (not an activation manifest)

[CEF build index](https://cef-builds.spotifycdn.com/index.json), macosarm64, stable, standard distribution:

- [CEF 156.0.35+gee5e2fa, Chromium 156.0.8078.149](https://cef-builds.spotifycdn.com/cef_binary_156.0.35%2Bgee5e2fa%2Bchromium-156.0.8078.149_macosarm64.tar.xz)
- Observed 239001192 bytes. SHA-1 matched the published index: `a528586c5d9649657eaa7c491b27a9aed9c5a3f9`.
- Local SHA-256: `a389c202b3a18e7696d3b60a9e42b4572422390fdfd717ea44c80b8642907145`. Not an independent publisher signature. The temporary archive was listed, not executed, then removed.
- [CEF branch policy](https://chromiumembedded.github.io/cef/branches_and_building#current-release-branches-supported) lists 8078 as extended through January 4, 2027. Its source build requirements exceed this host's SDK. That does not rule out a prebuilt framework. [Mac Extended releases](https://chromiumdash.appspot.com/fetch_releases?channel=Extended&platform=Mac&num=2) included 156.0.8078.159. Do not assume patch parity. Recheck support and advisories before selection.

## Packaging constraints

Preserve [CEF LICENSE.txt](https://github.com/chromiumembedded/cef/blob/ee5e2fa/LICENSE.txt) copyright, conditions and disclaimer with binaries; do not imply endorsement. Inventory Chromium third-party credits and binding notices before packaging. [Helper suffixes](https://github.com/chromiumembedded/cef/blob/ee5e2fa/cmake/cef_variables.cmake.in) include the base helper, Alerts, GPU, Plugin and Renderer. Place the framework and nested helper apps in Contents/Frameworks. Follow [Apple nested signing guidance](https://developer.apple.com/library/archive/technotes/tn2206/_index.html): sign nested code before the containing app and verify the final bundle. Entitlements still need native validation.

The [CEF helper example](https://github.com/chromiumembedded/cef/blob/ee5e2fa/tests/cefsimple/process_helper_mac.cc) initializes CefScopedSandboxContext before loading the framework with LoadInHelper. Keep sandbox support enabled and abort on initialization failure. Signing or the presence of sandbox headers alone does not prove enforcement in child processes.

## Engine security review — blocked, 2026-12-30

The [December 17 Mac Extended Stable announcement](https://chromereleases.googleblog.com/feeds/posts/default/-/Extended%20Stable%20updates?max-results=5) lists 17 security fixes in 156.0.8078.159, including critical CVE-2026-155242. Both the [CEF 8078 source pin](https://github.com/chromiumembedded/cef/blob/8078/CHROMIUM_BUILD_COMPATIBILITY.txt) and newest stable Apple Silicon archive still reference .149. The build index showed no Apple Silicon archive after December 17. This does not prove that all Chrome issues apply to CEF. No equivalent fix coverage was verified. Before running the adapter test, obtain a supported Apple Silicon CEF build with documented coverage of applicable fixes, verify its provenance and digest, and recheck current advisories. No browser executable was run.

## Binding review — native adapter test approved

[NuGet candidates](https://azuresearch-usnc.nuget.org/query?q=cef%20avalonia&take=60&prerelease=true) include CefGlue.Avalonia (120 series) and CefNet.Avalonia (105 series). [CefGlue.Next 158.8127.108](https://github.com/Deon-Berlin/CefGlue/tree/f1831832e5e8cb9c72c4cf54f9fadec46a0ff5e5) documents Mac ARM64 but targets Avalonia 11.3.14; neither Avalonia 12 compatibility nor sandboxed startup was established.

[DNCefView.Avalonia 12.0.3](https://api.nuget.org/v3-flatcontainer/dncefview.avalonia/12.0.3/dncefview.avalonia.nuspec) targets Avalonia 12 and references DNCefView 1.1.2. Inspected [macOS runtime packages](https://api.nuget.org/v3-flatcontainer/dncefview.runtime.macos/index.json) without executing them. Framework Info.plist CFBundleShortVersionString and local package SHA-256:

| Package | Framework | SHA-256 |
|---|---|---|
| 1.1.2 | 126.2.18.0 | 796a2e2164d39e4a9f3e21be64996b867d468a03e73ad21a1285b128fc5dd734 |
| 1.1.5 | 138.0.62.0 | 387d6cdb5b503fd0dda4d9c3ea3ecdd00ad0fe3cce512fcc63833d3450ab539e |
| 11.1.0 | 126.2.18.0 | 6b96ef6351efaa68c8ff24f8d80139248fdb0f988a37be9516c6c50cb38f7cd4 |

No reviewed package establishes the required combination of current security support, Avalonia 12 and sandboxed Apple Silicon helpers. This is not a native test failure. The user approved a Cercano-maintained native CEF adapter for the Phase 1 compatibility test only. Do not replace a package's framework without verifying interface compatibility.

## TODO — revisit the Apple Silicon source build after the Mac upgrade

Deferred at the user's request. After the upgrade, recheck the supported CEF branches and official Apple Silicon binaries first. If a verified, patched binary is available, skip the source build. Otherwise, check the current build requirements (macOS 26.6+, Xcode 27 and macOS 27 SDK for branch 8078). Verify the Chromium revision and CEF patch compatibility before building. The default 8078 checkout still used .149 at review time. Verify security coverage and sandboxed helpers before enabling previews.

## Upgrade follow-up

At each CEF update, check for a maintained Avalonia 12 package with current security support and sandboxed Apple Silicon helpers. When one is available, test it against the same packaged native checks before replacing the adapter. Do not defer engine security updates while waiting for a package. Recheck branch support before each test and stop using an expired or unpatched build.
