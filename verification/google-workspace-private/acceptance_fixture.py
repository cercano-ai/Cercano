"""Opt-in offline composition, only the pinned strict Tasks sample is exposed."""
import os
import sys
import socket
import asyncio
import json
import http.client
from urllib.parse import urlsplit
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
RUNTIME = ROOT / 'scratch/google-upstream-runtime'
COPY = RUNTIME / 'strict-copy'
# Explicit test-only append journal; never a credential persistence fallback.
EVENTS = sys.argv[sys.argv.index('--events') + 1] if '--events' in sys.argv else None
# Install before dependency/upstream imports: import-time persistence and real
# network must fail too. Runtime read restrictions are separate because Python
# and dependency initialization legitimately read their own installation data.
def import_sentinel(event, args):
    if event == 'open' and args[0] == EVENTS and args[2] == (os.O_WRONLY | os.O_APPEND | os.O_CLOEXEC):
        return
    if event in {'socket.connect', 'socket.connect_ex', 'socket.bind', 'socket.getaddrinfo',
                 'socket.gethostbyname', 'socket.gethostbyaddr', 'socket.sendto',
                 'subprocess.Popen', 'os.system', 'os.exec', 'os.posix_spawn',
                 'os.mkdir', 'os.remove', 'os.rmdir', 'os.rename', 'os.symlink',
                 'os.link', 'os.chmod', 'os.truncate'}:
        raise PermissionError('offline guard: ' + event)
    # fd3 and accepted Unix peers, plus asyncio's local socketpair, are allowed;
    # no new listener may bind and no socket may initiate a connection.
    if event == 'socket.__new__' and args[1] not in (socket.AF_UNIX, -1):
        raise PermissionError('offline socket guard')
    if event == 'open' and (
            isinstance(args[1], str) and any(c in args[1] for c in 'wax+') or
            isinstance(args[2], int) and args[2] & (
                os.O_WRONLY | os.O_RDWR | os.O_CREAT | os.O_TRUNC | os.O_APPEND)):
        raise PermissionError('offline write guard')

sys.addaudithook(import_sentinel)
sys.path.insert(0, str(COPY))
import mimetypes
mimetypes.knownfiles = []
mimetypes.init(files=[])
socket.has_ipv6 = False
import httplib2
import uvicorn
from importlib.metadata import version
from cercano_google_strict import private_admission as a, upstream_strict as s
from cercano_google_strict import private_launcher as launcher
from cercano_google_strict.workspace_app import create_private_workspace_app
import auth.google_auth as ga
import auth.service_decorator as sd
import auth.oauth21_session_store as store
import google.auth
import google.oauth2.credentials
import google.oauth2.service_account
import jwt
assert version('fastmcp') == '4.1.4' and version('uvicorn') == '0.44.0'
assert launcher._Owner is a._Owner and s.admission is a
assert 'private_admission' not in sys.modules
for name, module in tuple(sys.modules.items()):
    path = getattr(module, '__file__', None)
    if path:
        assert not Path(path).resolve().is_relative_to(RUNTIME / 'upstream')

def trap(*args, **kwargs):
    # Terminal, so FastMCP cannot turn a forbidden fallback into an expected error.
    os._exit(91)

for module, names in [(ga, ['start_auth_flow', 'get_credential_store',
                           'get_authenticated_google_service', '_find_any_credentials',
                           'check_client_secrets', '_acquire_http',
                           'save_credentials_to_session', 'get_oauth21_session_store']),
                      (sd, ['_get_auth_context', '_authenticate_service',
                            'get_authenticated_google_service_oauth21',
                            '_get_service_account_credentials', 'get_access_token']),
                      (store, ['get_oauth21_session_store', 'ensure_session_from_access_token']),
                      (google.auth, ['default']), (jwt, ['decode']),
                      (google.oauth2.credentials.Credentials, ['refresh']),
                      (google.oauth2.service_account.Credentials, ['refresh']),
                      (s.RequestCredentials, ['refresh'])]:
    for name in names:
        assert hasattr(module, name)
        setattr(module, name, trap)

CREATE = '--tasks-create' in sys.argv
SCOPE = 'https://www.googleapis.com/auth/tasks' if CREATE else 'https://www.googleapis.com/auth/tasks.readonly'
missing = sys.argv[1:] == ['missing']
# Read-only rendezvous capability supplied solely by this offline test.
barrier = Path(sys.argv[sys.argv.index('list-barrier') + 1]).resolve() if 'list-barrier' in sys.argv else None
exit_gate = Path(sys.argv[-1]).resolve() if 'ready-exit' in sys.argv else None
calls = 0
previous = None

def network(self, uri, method='GET', body=None, headers=None, **kwargs):
    global calls, previous
    if missing:
        os._exit(92)  # Missing-scope success requires a response, not child death.
    current = a.current_admission()
    assert current is not previous
    previous = current
    assert current.email == 'fake@example.test'
    assert current.granted_scopes == frozenset({SCOPE, 'openid', 'email'})
    assert headers['authorization'] == ('Bearer ACCESS_ROTATED' if 'rotated' in sys.argv else 'Bearer ACCESS_SENTINEL')
    s.check_destination(method, uri)
    target = urlsplit(uri)
    if CREATE:
        assert method == 'POST'
        assert uri == 'https://tasks.googleapis.com/tasks/v1/users/@me/lists?alt=json'
        assert body == '{"title": "Offline list"}'
        calls += 1
        if EVENTS:
            fd = os.open(EVENTS, os.O_WRONLY | os.O_APPEND | os.O_CLOEXEC)
            try:
                os.write(fd, (method + ' ' + uri + '\n' + body + '\n').encode())
            finally:
                os.close(fd)
        assert calls == 1, 'create resource request replayed'
        return httplib2.Response({'status': '200'}), b'{"id":"offline-created-id","title":"Offline list"}'
    assert method == 'GET'
    assert (target.scheme, target.netloc, target.path) == (
        'https', 'tasks.googleapis.com', '/tasks/v1/users/@me/lists')
    calls += 1
    if EVENTS:
        fd = os.open(EVENTS, os.O_WRONLY | os.O_APPEND | os.O_CLOEXEC)
        try:
            os.write(fd, (headers['authorization'].removeprefix('Bearer ') + '\n').encode())
        finally:
            os.close(fd)
    assert calls == 1, 'resource request replayed'
    return httplib2.Response({'status': '200'}), ('{"items":[{"id":"synthetic","title":"offline-call-%d"}]}' % calls).encode()

if CREATE:
    # Keep SingleAttemptHttp.request AND _conn_request intact. Only substitute
    # the socket/resource edge, so its real wire replay budget is exercised.
    class SyntheticResponse(http.client.HTTPResponse):
        status = 200
        reason = 'synthetic'
        def __init__(self):
            self.fp = None
            self.version = 11
        def getheaders(self):
            return [('content-type', 'application/json')]
        def read(self):
            return b'{"id":"offline-created-id","title":"Offline list"}'
    class SyntheticConnection:
        def __init__(self, host, *args, **kwargs):
            assert host == 'tasks.googleapis.com'
            self.sock = None
        def set_debuglevel(self, level):
            pass
        def connect(self):
            self.sock = object()
        def request(self, method, uri, body, headers):
            network(self, 'https://tasks.googleapis.com' + uri, method, body, headers)
        def getresponse(self):
            if '--ambiguous' in sys.argv:
                raise http.client.BadStatusLine('synthetic post-dispatch drop')
            return SyntheticResponse()
        def close(self):
            self.sock = None
    httplib2.SCHEME_TO_CONNECTION['https'] = SyntheticConnection
else:
    httplib2.Http.request = network

def runtime_reads(event, args):
    if event == 'open' and args[0] == EVENTS and args[2] == (os.O_WRONLY | os.O_APPEND | os.O_CLOEXEC):
        return
    if event == 'open' and isinstance(args[0], (str, bytes, os.PathLike)):
        p = Path(os.fsdecode(args[0])).resolve()
        if args[2] & (os.O_WRONLY | os.O_RDWR | os.O_CREAT | os.O_TRUNC | os.O_APPEND):
            raise PermissionError('offline write guard')
        if not (p.is_relative_to(COPY) or p.is_relative_to(RUNTIME / 'venv') or
                p.is_relative_to(Path(sys.base_prefix).resolve()) or
                p == barrier or p == exit_gate or
                str(p) in {'/dev/null', '/etc/localtime', '/private/etc/localtime',
                           '/System/Library/CoreServices/SystemVersion.plist'}):
            raise PermissionError('offline read guard')

sys.addaudithook(runtime_reads)

# Explicit audited fixture-only capability, NOT a production approval/default.
policy = s.ApprovedToolPolicy(
    'gtasks.tasks_tools.list_task_lists', 'tasks', 'v1', frozenset({SCOPE})) if not CREATE else s.TasksCreatePolicy()

def factory():
    if exit_gate is not None:
        import threading
        def exit_on_command():
            with open(exit_gate, 'rb', buffering=0) as gate:
                assert gate.read(1) == b'X'
            os._exit(94)
        threading.Thread(target=exit_on_command, daemon=True).start()
    app = create_private_workspace_app(policy)
    assert 'core.server' not in sys.modules
    assert store._global_store is None
    # Inspect the actual factory's closed-over ASGI app, without replacing it.
    # Fail if OAuth/login/callback/discovery or any other route is added.
    import inspect
    resource = inspect.getclosurevars(app).nonlocals['app']
    assert [route.path for route in resource.routes] == ['/mcp']
    if barrier is None:
        return app

    async def gated(scope, receive, send):
        is_list = False
        body = bytearray()
        async def observed_receive():
            nonlocal is_list
            message = await receive()
            if message['type'] == 'http.request':
                body.extend(message.get('body', b''))
                if not message.get('more_body', False):
                    try:
                        is_list = json.loads(body).get('method') == 'tools/list'
                    except (ValueError, AttributeError):
                        pass
            return message
        async def gated_send(message):
            nonlocal is_list
            if is_list and message['type'] == 'http.response.start':
                is_list = False
                def wait_release():
                    # Opening the Go writer proves the real list response has
                    # reached this barrier. No timer and no synthetic catalog.
                    with open(barrier, 'rb', buffering=0) as gate:
                        return gate.read(1)
                command = await asyncio.to_thread(wait_release)
                if command == b'X':
                    os._exit(93)
                assert command == b'R'
            await send(message)
        await app(scope, observed_receive, gated_send)
    return gated

# Missing scope reaches the strict decorator, not an invented credential context.
launcher.run_private(factory, required_scopes=frozenset({'scope-a'} if missing else {SCOPE}))
