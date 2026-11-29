"""Opt-in offline composition, only the pinned strict Tasks sample is exposed."""
import os
import sys
import socket
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
RUNTIME = ROOT / 'scratch/google-upstream-runtime'
COPY = RUNTIME / 'strict-copy'
# Install before dependency/upstream imports: import-time persistence and real
# network must fail too. Runtime read restrictions are separate because Python
# and dependency initialization legitimately read their own installation data.
def import_sentinel(event, args):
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

SCOPE = 'https://www.googleapis.com/auth/tasks.readonly'
missing = sys.argv[1:] == ['missing']
calls = 0
previous = None

def network(self, uri, method='GET', body=None, headers=None, **kwargs):
    global calls, previous
    if missing:
        os._exit(92)  # Missing-scope success requires a response, not child death.
    current = a.current_admission()
    assert current is not previous
    previous = current
    assert current.email == 'test@example.test'
    assert current.granted_scopes == frozenset({SCOPE})
    assert headers['authorization'] == 'Bearer old-access'
    s.check_destination(method, uri)
    calls += 1
    if calls == 2:
        return httplib2.Response({'status': '401'}), b'{}'
    return httplib2.Response({'status': '200'}), ('{"items":[{"id":"synthetic","title":"offline-call-%d"}]}' % calls).encode()

httplib2.Http.request = network

def runtime_reads(event, args):
    if event == 'open' and isinstance(args[0], (str, bytes, os.PathLike)):
        p = Path(os.fsdecode(args[0])).resolve()
        if args[2] & (os.O_WRONLY | os.O_RDWR | os.O_CREAT | os.O_TRUNC | os.O_APPEND):
            raise PermissionError('offline write guard')
        if not (p.is_relative_to(COPY) or p.is_relative_to(RUNTIME / 'venv') or
                p.is_relative_to(Path(sys.base_prefix).resolve()) or
                str(p) in {'/dev/null', '/etc/localtime', '/private/etc/localtime',
                           '/System/Library/CoreServices/SystemVersion.plist'}):
            raise PermissionError('offline read guard')

sys.addaudithook(runtime_reads)

# Explicit audited fixture-only capability, NOT a production approval/default.
policy = s.ApprovedToolPolicy(
    'gtasks.tasks_tools.list_task_lists', 'tasks', 'v1', frozenset({SCOPE}))

def factory():
    app = create_private_workspace_app(policy)
    assert 'core.server' not in sys.modules
    assert store._global_store is None
    # Inspect the actual factory's closed-over ASGI app, without replacing it.
    # Fail if OAuth/login/callback/discovery or any other route is added.
    import inspect
    resource = inspect.getclosurevars(app).nonlocals['app']
    assert [route.path for route in resource.routes] == ['/mcp']
    return app

# Missing scope reaches the strict decorator, not an invented credential context.
launcher.run_private(factory, required_scopes=frozenset({'scope-a'} if missing else {SCOPE}))
