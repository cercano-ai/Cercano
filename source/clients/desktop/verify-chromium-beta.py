#!/usr/bin/env python3
"""Fail-closed static check of the local Cercano Chromium beta bundle.

Usage: verify-chromium-beta.py <Cercano.app> <extracted-cef-root> <patched-libAvalonia.Native.OSX.dylib>

Reuses the CEF probe checks (helpers, framework resources, versions, notices,
architecture, signature). Passing is not release approval: the pinned runtime
is a blocked candidate. Nothing is loaded or launched.
"""
import pathlib
import plistlib
import subprocess
import sys

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parent.parent / "desktop.nativecheck" / "cef"))
import verify_bundle as vb  # noqa: E402

EXE = "Cercano.Desktop"
BUNDLE_ID = "ai.cercano.desktop"
# CEF resolves sandboxed helpers as "<main executable> Helper*.app", so the
# sample helpers are renamed from "cefsimple Helper..." to match EXE.
HELPERS = {EXE + h[len("cefsimple"):] for h in vb.HELPERS}
assert len(HELPERS) == len(vb.HELPERS) and all(h.startswith("cefsimple Helper") for h in vb.HELPERS)
REQUIRED_MACOS = [
    EXE,
    "desktop-launch",
    "libCercanoChromium.dylib",
    "libCercanoAlerts.dylib",
    "libAvaloniaNative.dylib",
]
# Single-file publish embeds these in the apphost bundle manifest.
EMBEDDED_IN_EXE = [b"Cercano.Desktop.dll", b"Cercano.Desktop.runtimeconfig.json"]
# P/Invoke entry points declared in ChromiumBeta.cs (Mach-O adds a leading underscore).
BETA_EXPORTS = {f"_beta_{n}" for n in
                ["prepare", "init", "create", "create_html", "attach", "close", "command", "pump", "shutdown"]}


def verify(app, root, patched):
    need = vb.need
    contents = app / "Contents"
    mac = contents / "MacOS"
    frameworks = contents / "Frameworks"
    fw = frameworks / vb.FRAMEWORK
    need(app.is_dir() and app.name == "Cercano.app", f"bundle must be Cercano.app: {app}")
    need(root.is_dir(), f"missing extracted root: {root}")
    for name in REQUIRED_MACOS:
        need((mac / name).is_file(), f"missing {name}")
    need(not (mac / "cefsimple").exists(), "sample executable present")
    exe = (mac / EXE).read_bytes()
    for name in EMBEDDED_IN_EXE:
        need(name in exe, f"single-file apphost does not embed {name.decode()}")
    loose = sorted(p.name for p in mac.iterdir() if p.suffix in (".dll", ".pdb") or p.name.endswith(".runtimeconfig.json"))
    need(not loose, f"loose managed files in Contents/MacOS: {loose}")
    need(not (mac / "Icons").exists(), "Icons must not remain in Contents/MacOS")
    need((contents / "Resources" / "Cercano.icns").is_file(), "missing Resources/Cercano.icns")
    need((contents / "Resources" / "Icons").is_dir(), "missing Resources/Icons")

    exports = vb.run("nm", "-arch", "arm64", "-gUj", str(mac / "libCercanoChromium.dylib"))
    need(exports.returncode == 0, "nm failed on libCercanoChromium.dylib")
    missing = sorted(BETA_EXPORTS - set(exports.stdout.split()))
    need(not missing, f"libCercanoChromium.dylib missing exports: {missing}")

    with open(contents / "Info.plist", "rb") as f:
        info = plistlib.load(f)
    need(info.get("CFBundleExecutable") == EXE, f"CFBundleExecutable must be {EXE}")
    need(info.get("CFBundleIdentifier") == BUNDLE_ID, "unexpected bundle identifier")

    for name in [EXE, "libCercanoChromium.dylib", "libCercanoAlerts.dylib", "libAvaloniaNative.dylib"]:
        vb.arm64_only(mac / name)
    vb.arm64_only(fw / "Chromium Embedded Framework")

    need(patched.is_file(), f"missing patched input: {patched}")
    # Ad hoc signing changes the file bytes. Reproduce that step on an independent copy.
    import shutil
    import tempfile
    with tempfile.TemporaryDirectory() as directory:
        expected_lib = pathlib.Path(directory) / 'libAvaloniaNative.dylib'
        shutil.copyfile(patched, expected_lib)
        subprocess.run(['/usr/bin/codesign', '-s', '-', '--force', str(expected_lib)], check=True)
        need(vb.sha256(mac / expected_lib.name) == vb.sha256(expected_lib), 'Avalonia native library is not the signed patched input')
    syms = vb.run("nm", "-arch", "arm64", "-gUj", str(mac / "libAvaloniaNative.dylib"))
    need(syms.returncode == 0, "nm failed on Avalonia native library")
    need("_OBJC_CLASS_$_AVNExtensionDropdownHandler" in syms.stdout.split(), "Avalonia patch symbol missing")

    found = {p.name for p in frameworks.iterdir()} if frameworks.is_dir() else set()
    expected = {f"{h}.app" for h in HELPERS} | {vb.FRAMEWORK}
    need(found == expected, f"unexpected Frameworks contents: extra={sorted(found - expected)} missing={sorted(expected - found)}")
    for helper in sorted(HELPERS):
        hcontents = frameworks / f"{helper}.app" / "Contents"
        hmac = hcontents / "MacOS"
        names = sorted(p.name for p in hmac.iterdir()) if hmac.is_dir() else []
        need(names == [helper], f"unexpected helper executables for {helper}: {names}")
        vb.arm64_only(hmac / helper)
        with open(hcontents / "Info.plist", "rb") as f:
            hinfo = plistlib.load(f)
        for key in ("CFBundleExecutable", "CFBundleName", "CFBundleDisplayName"):
            need(hinfo.get(key) == helper, f"helper {key} mismatch for {helper}: {hinfo.get(key)}")
        hid = hinfo.get("CFBundleIdentifier") or ""
        need(hid.startswith(BUNDLE_ID + ".helper"), f"unexpected helper identifier for {helper}: {hid}")

    for name in vb.RESOURCES:
        p = fw / "Resources" / name
        need(p.is_file() and p.stat().st_size > 0, f"missing framework resource: {name}")

    pin = __import__("json").loads(vb.PIN.read_text())
    cand = pin.get("blockedCandidate") or {}
    cef, cef_num, chrome = vb.header_versions(root)
    need(cand.get("cef") == cef, f"CEF version mismatch: pinned={cand.get('cef')} header={cef}")
    need(cand.get("chromium") == chrome, f"Chromium version mismatch: pinned={cand.get('chromium')} header={chrome}")
    with open(fw / "Resources" / "Info.plist", "rb") as f:
        short = plistlib.load(f).get("CFBundleShortVersionString")
    need(short == f"{cef_num}.0", f"framework plist version mismatch: {short} vs {cef_num}")

    for name in vb.NOTICES:
        packaged = contents / "Resources" / name
        need(packaged.is_file(), f"missing packaged notice: {name}")
        need(vb.sha256(packaged) == vb.sha256(root / name), f"notice differs from original: {name}")

    res = vb.run("codesign", "--verify", "--deep", "--strict", str(app))
    need(res.returncode == 0, f"codesign verification failed: {res.stderr.strip()}")
    import os
    import re
    identity = os.environ.get('CERCANO_DESKTOP_EXPECTED_SIGNER', '-')
    if identity == '-':
        sig = vb.run('codesign', '-dv', str(app))
        need(sig.returncode == 0 and 'Signature=adhoc' in sig.stderr, 'app is not ad hoc signed')
    else:
        need(re.fullmatch(r'[0-9a-fA-F]{40}', identity), 'expected a certificate fingerprint')
        requirement = f'identifier "{BUNDLE_ID}" and certificate leaf = H"{identity}"'
        sig = vb.run('codesign', '--verify', '-R=' + requirement, str(app))
        need(sig.returncode == 0, f'desktop signing identity mismatch: {sig.stderr.strip()}')
    return cef


def main(argv):
    if len(argv) != 4:
        print(__doc__.strip().splitlines()[2], file=sys.stderr)
        return 2
    try:
        cef = verify(*(pathlib.Path(a).resolve() for a in argv[1:]))
    except vb.Failure as e:
        print(f"beta verification FAILED: {e}", file=sys.stderr)
        return 1
    except Exception as e:  # fail closed
        print(f"beta verification FAILED (error): {type(e).__name__}: {e}", file=sys.stderr)
        return 1
    print(f"beta bundle verification passed (local beta only, not release approval): CEF {cef}", file=sys.stderr)
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
