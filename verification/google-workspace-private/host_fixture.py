"""Reviewed local-only synthetic adapter; deliberately no Workspace imports."""
import os
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
RUNTIME = HERE.parents[1] / "scratch/google-upstream-runtime"
MODULE = HERE.parents[1] / "source/server/integrations/google_workspace"
blocked = []

def deny(event):
    blocked.append(event)
    raise PermissionError("local-only probe denied: " + event)

def audit(event, args):
    if event in {"socket.connect", "socket.connect_ex", "socket.bind", "socket.getaddrinfo",
                 "socket.gethostbyname", "socket.gethostbyaddr", "socket.sendto",
                 "subprocess.Popen", "os.system", "os.exec", "os.posix_spawn"}:
        deny(event)
    if event == "socket.__new__" and args[1] not in (1, -1):  # -1: auto-detect inherited fd family; cannot create new socket  # AF_UNIX only, incl. asyncio self-pipe
        deny(event)
    if event == "import" and (args[0].split('.')[0] in {"auth", "core", "google", "googleapiclient"}):
        deny("upstream/google import")
    if event == "open" and isinstance(args[0], (str, bytes, os.PathLike)):
        p = Path(os.fsdecode(args[0])).resolve()
        if args[2] & (os.O_WRONLY | os.O_RDWR | os.O_CREAT | os.O_TRUNC | os.O_APPEND):
            deny("file write")
        allowed = p.is_relative_to(HERE) or p.is_relative_to(MODULE) or (p.is_relative_to(RUNTIME) and not p.is_relative_to(RUNTIME / "upstream"))
        if not allowed and str(p) not in {"/dev/null", "/etc/localtime", "/private/etc/localtime", "/System/Library/CoreServices/SystemVersion.plist"}:
            deny("file read")
    if event in {"os.mkdir", "os.remove", "os.rmdir", "os.rename", "os.symlink", "os.link", "os.chmod"}:
        deny(event)

sys.addaudithook(audit)
import mimetypes
import socket
mimetypes.knownfiles = []
mimetypes.init(files=[])
socket.has_ipv6 = False
import asyncio
from importlib.metadata import version
from fastmcp import FastMCP
import uvicorn
assert version("fastmcp") == "4.1.4" and version("uvicorn") == "0.44.0", "unreviewed runtime"

# Explicitly synthetic fixture: no upstream Workspace adapter is imported.
MODULE = HERE.parents[1] / "source/server/integrations/google_workspace"
sys.path.insert(0, str(MODULE))
from private_admission import AdmissionDenied, current_admission, _credential_token
from private_launcher import run_private
import contextlib

@contextlib.asynccontextmanager
async def lifespan(server):
    try:
        current_admission()
    except AdmissionDenied:
        pass
    else:
        raise AssertionError("startup inherited request authority")
    if sys.argv[1:] == ["fail-lifespan"]:
        raise RuntimeError("synthetic startup failure")
    if sys.argv[1:] == ["slow"]:
        print("LIFESPAN_STARTING", flush=True)
        await asyncio.sleep(4)
    yield
    print("LIFESPAN_STOPPED", flush=True)

def factory():
    assert all(not os.get_inheritable(fd) for fd in (3, 4, 5))
    mcp = FastMCP("explicitly-synthetic-private-admission", lifespan=lifespan, mask_error_details=True)
    mutations = 0
    previous = None
    @mcp.tool
    async def inspect_private_request(generation: str, mutate: bool = False, fail: bool = False) -> dict:
        nonlocal mutations, previous
        import hashlib
        a = current_admission()
        def opaque(kind, value):
            return hashlib.sha256(('cercano.googleworkspace.private-metadata.v1/' + kind + '\0' + value).encode()).hexdigest()
        fresh_context = previous is not a
        previous = a
        if mutate:
            mutations += 1
        if fail:
            raise RuntimeError('synthetic mutation response lost')
        return {"mutations": mutations, "fresh_context": fresh_context, "exact_metadata": (
            a.subject == 'test-subject' and a.email == 'test@example.test'
            and a.client_id == 'configured-test-client' and a.generation == generation
            and a.connection == opaque('connection', 'test')
            and a.credential_revision == opaque('revision', 'r')
            and a.granted_scopes == frozenset({'scope-a', 'scope-b'})
            and _credential_token() == 'old-access')}
    app = mcp.http_app(path="/mcp", transport="http", json_response=True,
                       stateless_http=False, host_origin_protection=True,
                       allowed_hosts=["private.invalid"])
    async def checked(scope, receive, send):
        if scope["type"] == "http":
            assert not any(k.lower() in (b"authorization", b"x-cercano-private-metadata")
                           for k, _ in scope["headers"])
        await app(scope, receive, send)
    return checked

if sys.argv[1:] == ["guard-study"]:
    import subprocess
    for op in (lambda: socket.socket(socket.AF_INET, socket.SOCK_STREAM),
               lambda: socket.getaddrinfo("probe.invalid", 443),
               lambda: subprocess.Popen(["/not-executed"])):
        try:
            op()
        except PermissionError:
            pass
        else:
            raise AssertionError("guard failed")
    assert len(blocked) == 3
    print("PASS guard AF_INET/DNS/subprocess denied")
else:
    run_private(factory, required_scopes=frozenset({"scope-a", "scope-b"}))
    assert not any(n == "google" or n.startswith(("google.", "googleapiclient", "auth.", "core.")) for n in sys.modules)
    print("CHILD_OK guard_blocks=" + str(len(blocked)) + " fastmcp=" + version("fastmcp") + " uvicorn=" + version("uvicorn"), flush=True)
