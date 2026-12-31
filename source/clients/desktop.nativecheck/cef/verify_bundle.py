#!/usr/bin/env python3
"""Fail-closed integrity probe for the packaged CEF native check bundle.

Usage: verify_bundle.py <bundle.app> <extracted-cef-root>

This is a probe only. Passing it is not a release approval: the pinned
runtime in browser-build.json is a blocked candidate.
"""
import hashlib
import json
import pathlib
import plistlib
import re
import subprocess
import sys

HERE = pathlib.Path(__file__).resolve().parent
PIN = HERE.parent.parent / "browser-build.json"
FRAMEWORK = "Chromium Embedded Framework.framework"
HELPERS = {
    "cefsimple Helper",
    "cefsimple Helper (Alerts)",
    "cefsimple Helper (GPU)",
    "cefsimple Helper (Plugin)",
    "cefsimple Helper (Renderer)",
}
RESOURCES = [
    "Info.plist",
    "icudtl.dat",
    "resources.pak",
    "chrome_100_percent.pak",
    "chrome_200_percent.pak",
    "v8_context_snapshot.arm64.bin",
]
NOTICES = ["CREDITS.html", "LICENSE.txt"]


class Failure(Exception):
    pass


def need(cond, msg):
    if not cond:
        raise Failure(msg)


def run(*cmd):
    return subprocess.run(cmd, capture_output=True, text=True)


def arm64_only(path):
    need(path.is_file(), f"missing binary: {path}")
    res = run("lipo", "-archs", str(path))
    need(res.returncode == 0, f"lipo failed for {path}: {res.stderr.strip()}")
    need(res.stdout.split() == ["arm64"], f"not arm64-only: {path}: {res.stdout.strip()}")


def sha256(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def header_versions(root):
    text = (root / "include" / "cef_version.h").read_text()
    def define(name, quoted=False):
        pat = rf'#define {name} "([^"]+)"' if quoted else rf"#define {name} (\d+)"
        m = re.search(pat, text)
        need(m is not None, f"cef_version.h missing {name}")
        return m.group(1)
    cef = define("CEF_VERSION", True)
    cef_num = ".".join(define(f"CEF_VERSION_{p}") for p in ("MAJOR", "MINOR", "PATCH"))
    chrome = ".".join(define(f"CHROME_VERSION_{p}") for p in ("MAJOR", "MINOR", "BUILD", "PATCH"))
    return cef, cef_num, chrome


def verify(app, root):
    need(app.is_dir() and app.suffix == ".app", f"not a bundle: {app}")
    need(root.is_dir(), f"missing extracted root: {root}")
    contents = app / "Contents"
    mac = contents / "MacOS"
    frameworks = contents / "Frameworks"
    fw = frameworks / FRAMEWORK

    arm64_only(mac / "cefsimple")
    arm64_only(mac / "libprobe.dylib")
    arm64_only(fw / "Chromium Embedded Framework")

    found = {p.name for p in frameworks.iterdir()} if frameworks.is_dir() else set()
    expected = {f"{h}.app" for h in HELPERS} | {FRAMEWORK}
    need(found == expected, f"unexpected Frameworks contents: extra={sorted(found - expected)} missing={sorted(expected - found)}")
    for helper in sorted(HELPERS):
        hmac = frameworks / f"{helper}.app" / "Contents" / "MacOS"
        need(hmac.is_dir(), f"missing helper MacOS dir: {helper}")
        names = sorted(p.name for p in hmac.iterdir())
        need(names == [helper], f"unexpected helper executables for {helper}: {names}")
        arm64_only(hmac / helper)

    res_dir = fw / "Resources"
    for name in RESOURCES:
        p = res_dir / name
        need(p.is_file() and p.stat().st_size > 0, f"missing framework resource: {name}")

    pin = json.loads(PIN.read_text())
    need(pin.get("platform") == "osx-arm64", "pinned platform is not osx-arm64")
    cand = pin.get("blockedCandidate") or {}
    cef, cef_num, chrome = header_versions(root)
    need(cand.get("cef") == cef, f"CEF version mismatch: pinned={cand.get('cef')} header={cef}")
    need(cand.get("chromium") == chrome, f"Chromium version mismatch: pinned={cand.get('chromium')} header={chrome}")
    need(cef.endswith(f"+chromium-{chrome}"), f"header CEF/Chromium disagree: {cef} vs {chrome}")
    with open(res_dir / "Info.plist", "rb") as f:
        plist = plistlib.load(f)
    short = plist.get("CFBundleShortVersionString")
    need(short == f"{cef_num}.0", f"framework plist version mismatch: {short} vs {cef_num}")

    for name in NOTICES:
        packaged = contents / "Resources" / name
        original = root / name
        need(original.is_file(), f"missing original notice: {original}")
        need(packaged.is_file(), f"missing packaged notice: {name}")
        need(sha256(packaged) == sha256(original), f"notice differs from original: {name}")

    res = run("codesign", "--verify", "--deep", "--strict", str(app))
    need(res.returncode == 0, f"codesign verification failed: {res.stderr.strip()}")
    return cef


def main(argv):
    if len(argv) != 3:
        print("usage: verify_bundle.py <bundle.app> <extracted-cef-root>", file=sys.stderr)
        return 2
    try:
        cef = verify(pathlib.Path(argv[1]).resolve(), pathlib.Path(argv[2]).resolve())
    except Failure as e:
        print(f"bundle verification FAILED: {e}", file=sys.stderr)
        return 1
    except Exception as e:  # fail closed on anything unexpected
        print(f"bundle verification FAILED (error): {type(e).__name__}: {e}", file=sys.stderr)
        return 1
    print(f"bundle verification passed (probe only, not release approval): CEF {cef}", file=sys.stderr)
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
