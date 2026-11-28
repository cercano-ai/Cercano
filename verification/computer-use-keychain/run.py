#!/usr/bin/env python3
"""Compile by default. Live Keychain access requires explicit --run-approved."""
import argparse
import os
from pathlib import Path
import signal
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parent


def bounded(argv, seconds, live=False):
    child = subprocess.Popen(argv, cwd=ROOT, start_new_session=True,
                             stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                             text=True)
    try:
        output, _ = child.communicate(timeout=seconds)
    except BaseException:
        # Request cooperative cleanup first; a blocked native API may not return.
        try:
            os.killpg(child.pid, signal.SIGTERM)
        except ProcessLookupError:
            pass
        try:
            output, _ = child.communicate(timeout=5)
        except subprocess.TimeoutExpired:
            try:
                os.killpg(child.pid, signal.SIGKILL)
            except ProcessLookupError:
                pass
            output, _ = child.communicate()
        print(output, end="", flush=True)
        if live:
            print("INDETERMINATE: interrupted/timed-out live run; owned item may remain. "
                  "Retain printed exact selectors for manual review; no automatic retry/delete.",
                  flush=True)
        raise
    print(output, end="", flush=True)
    if child.returncode:
        raise subprocess.CalledProcessError(child.returncode, argv)
    return output.strip()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--compile-only", action="store_true")
    mode.add_argument("--self-test", action="store_true",
                      help="in-memory lifecycle/failure tests; no store calls")
    mode.add_argument("--run-approved", action="store_true",
                      help="LIVE disposable credential lifecycle; requires prior review/approval")
    args = parser.parse_args()
    if sys.platform != "darwin":
        parser.error("macOS SDK required; no emulated OS results")
    # Child core dumps must not retain in-memory synthetic values.
    import resource
    resource.setrlimit(resource.RLIMIT_CORE, (0, 0))
    sdk = bounded(["xcrun", "--show-sdk-path"], 10)
    clang = bounded(["xcrun", "--find", "clang"], 10)
    # Only this harness's random temporary build directory is removed.
    with tempfile.TemporaryDirectory(prefix="cercano-keychain-build-") as temp:
        binary = Path(temp) / "keychain-probe"
        bounded([clang, "-std=c11", "-D_DARWIN_C_SOURCE", "-Wall", "-Wextra",
                 "-Werror", "-isysroot", sdk, str(ROOT / "probe.c"), "-o", str(binary),
                 "-framework", "Security", "-framework", "CoreFoundation"], 30)
        print("compile=PASS (-Wall -Wextra -Werror)", flush=True)
        if args.self_test:
            bounded([str(binary), "--self-test"], 10)
        elif args.run_approved:
            bounded([str(binary), "--run-approved"], 20, live=True)
        else:
            print("compile-only: probe NOT executed; no live store access")


if __name__ == "__main__":
    try:
        main()
    except (subprocess.SubprocessError, KeyboardInterrupt) as error:
        sys.exit(f"BLOCKED/FAIL: {error}")
