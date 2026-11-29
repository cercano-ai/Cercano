"""Bounded source probes: install audit guard before third-party imports."""
import os
import sys
from pathlib import Path

HARNESS = Path(__file__).resolve().parent
ROOT = HARNESS.parents[1] / "scratch" / "google-upstream-runtime"
UPSTREAM = ROOT / "upstream"
blocked = []

def deny(event, detail):
    blocked.append((event, str(detail)))
    print(f"OFFLINE GUARD BLOCKED {event}: {detail}", file=sys.stderr)
    raise PermissionError(f"offline guard: {event}")

def audit(event, args):
    if event in {"socket.connect", "socket.connect_ex", "socket.getaddrinfo",
                 "socket.gethostbyname", "socket.gethostbyaddr", "socket.sendto",
                 "socket.bind", "subprocess.Popen", "os.system", "os.exec", "os.posix_spawn"}:
        deny(event, args)
    if event == "open" and isinstance(args[0], (str, bytes, os.PathLike)):
        path = Path(os.fsdecode(args[0])).resolve()
        writing = bool(args[2] & (os.O_WRONLY | os.O_RDWR | os.O_CREAT | os.O_TRUNC | os.O_APPEND))
        if writing and str(path) != "/dev/null" and (not path.is_relative_to(ROOT) or path.is_relative_to(UPSTREAM)):
            deny(event, path)
        if not (path.is_relative_to(ROOT) or path.is_relative_to(HARNESS)) and str(path) not in {"/dev/null", "/etc/localtime", "/private/etc/localtime", "/System/Library/CoreServices/SystemVersion.plist"}:
            deny(event, path)
    if event in {"os.mkdir", "os.remove", "os.rmdir", "os.rename", "os.symlink", "os.link", "os.chmod"}:
        for value in args[:2] if event in {"os.rename", "os.symlink", "os.link"} else args[:1]:
            if isinstance(value, (str, bytes, os.PathLike)) and (not Path(os.fsdecode(value)).resolve().is_relative_to(ROOT) or Path(os.fsdecode(value)).resolve().is_relative_to(UPSTREAM)):
                deny(event, value)

sys.addaudithook(audit)
# Prevent stdlib system MIME reads and urllib3 IPv6 bind capability probing.
import mimetypes
import socket
mimetypes.knownfiles = []
mimetypes.init(files=[])
socket.has_ipv6 = False
sys.path.insert(0, str(UPSTREAM))
os.chdir(UPSTREAM)
mode = sys.argv[1]
if mode == "guard-check":
    sys.path.insert(0, str(HARNESS))
    try:
        import guard_import
    except PermissionError:
        print("IMPORT-TIME DNS DENIED (expected); guard exit must be 97")
    else:
        raise AssertionError("import-time DNS was not denied")
    result = 0
elif mode == "imports":
    import importlib
    import importlib.metadata
    for name in ("fastmcp", "google.auth", "googleapiclient.discovery", "httpx",
                 "auth.external_oauth_provider", "auth.oauth21_session_store", "auth.service_decorator"):
        importlib.import_module(name)
        print(f"IMPORT OK {name}")
    print(f"Python {sys.version}")
    for name in ("fastmcp", "google-auth", "google-api-python-client", "httpx", "pytest", "pytest-asyncio"):
        print(f"{name}=={importlib.metadata.version(name)}")
    result = 0
elif mode in {"tests", "contracts"}:
    import pytest
    result = pytest.main(["-v", "-m", "not integration", "-p", "no:cacheprovider", "-p", "pytest_asyncio.plugin",
                          "--basetemp", str(ROOT / "tmp" / "pytest"),
                          "tests/auth/test_external_oauth_provider.py" if mode == "tests" else str(HARNESS / "test_contract.py"),
                          "--tb=short", "--rootdir", str(UPSTREAM)])
else:
    raise ValueError(mode)
print(f"OFFLINE GUARD blocked events: {len(blocked)}")
sys.exit(97 if blocked else result)
