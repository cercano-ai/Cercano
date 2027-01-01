#!/usr/bin/env python3
"""Installed SDK/compiler only; bounded child groups and owned temporary files."""
import os
from pathlib import Path
import signal
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parent


def bounded(argv, seconds):
    p = subprocess.Popen(argv, cwd=ROOT, start_new_session=True,
                         stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
    try:
        output, _ = p.communicate(timeout=seconds)
    except BaseException:
        # This is the new process group created solely for this command; never
        # target a pre-existing process or discover/kill anything by name.
        try:
            os.killpg(p.pid, signal.SIGKILL)
        except ProcessLookupError:
            pass
        output, _ = p.communicate()
        print(output, end="", flush=True)
        raise
    print(output, end="", flush=True)
    if p.returncode:
        raise subprocess.CalledProcessError(p.returncode, argv)
    return output.strip()


if sys.platform != "darwin":
    sys.exit("BLOCKED: macOS SDK APIs required; no emulated OS results")

sdk = bounded(["xcrun", "--show-sdk-path"], 10)
clang = bounded(["xcrun", "--find", "clang"], 10)
build = ROOT / ".build"
build.mkdir(exist_ok=True)
binary = build / "session-probe"
bounded([clang, "-std=c11", "-Wall", "-Wextra", "-Werror", "-isysroot", sdk,
         str(ROOT / "probe.c"), "-o", str(binary), "-framework", "Security",
         "-framework", "CoreGraphics", "-framework", "CoreFoundation", "-lbsm"], 30)
# /private/tmp keeps the pathname within Darwin's short sockaddr_un limit.
# mkdtemp creates a random, owned mode-0700 directory; umask and chmod restrict
# the socket to 0600. Only TemporaryDirectory's own directory is removed.
with tempfile.TemporaryDirectory(prefix="cua-session-", dir="/private/tmp") as temp:
    info = os.lstat(temp)
    if info.st_uid != os.geteuid() or (info.st_mode & 0o777) != 0o700:
        sys.exit("BLOCKED: unexpected private temporary-directory ownership/mode")
    bounded([str(binary), str(Path(temp) / "peer.sock")], 15)
print("cleanup=owned temporary directory removed; probe processes reaped")
