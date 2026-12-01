"""Offline list_tasks host fixture; explicit capability, not catalog approval."""
import hashlib
import http.client
import json
import os
from pathlib import Path
import socket
import sys
from urllib.parse import parse_qsl

RUNTIME, EVENTS, ATTEMPTS, MODE = sys.argv[1:]
RUNTIME = Path(RUNTIME).resolve(strict=True)
# The remaining (invalid-argument) modes deliberately permit no send.
MAX_RESULTS = {'short-first-page': '3', 'empty-first-page': '20',
               'too-many-response-items': '1', 'oversize-response-token': '3'}
COPY = RUNTIME / 'strict-copy'
assert Path(sys.prefix).resolve() == RUNTIME / 'venv'
assert Path(sys.base_prefix).resolve().is_relative_to(RUNTIME / 'python')


def append_event(path, record):
    fd = os.open(path, os.O_WRONLY | os.O_APPEND | os.O_CLOEXEC)
    try:
        data = (json.dumps(record, sort_keys=True) + '\n').encode()
        assert os.write(fd, data) == len(data)
    finally:
        os.close(fd)


# Install before dependency/upstream imports: import-time persistence and real
# network must fail too. Runtime read restrictions are separate because Python
# and dependency initialization legitimately read their own installation data.
def import_sentinel(event, args):
    if event == 'open' and args[0] in (EVENTS, ATTEMPTS) and args[2] == (os.O_WRONLY | os.O_APPEND | os.O_CLOEXEC):
        return
    if event in {'socket.connect', 'socket.connect_ex', 'socket.bind', 'socket.getaddrinfo',
                 'socket.gethostbyname', 'socket.gethostbyaddr', 'socket.sendto'} or (
            event == 'socket.__new__' and args[1] not in (socket.AF_UNIX, -1)):
        # Make an out-of-band follow attempt visible even if a caller catches the
        # guard's exception. Never record its destination or socket arguments.
        append_event(ATTEMPTS, {'event': 'forbidden_network'})
        raise PermissionError('offline socket guard')
    if event in {'subprocess.Popen', 'os.system', 'os.exec', 'os.posix_spawn',
                 'os.mkdir', 'os.remove', 'os.rmdir', 'os.rename', 'os.symlink',
                 'os.link', 'os.chmod', 'os.truncate'}:
        raise PermissionError('offline guard: ' + event)
    if event == 'open' and (
            isinstance(args[1], str) and any(c in args[1] for c in 'wax+') or
            isinstance(args[2], int) and args[2] & (
                os.O_WRONLY | os.O_RDWR | os.O_CREAT | os.O_TRUNC | os.O_APPEND)):
        raise PermissionError('offline write guard')

sys.addaudithook(import_sentinel)
# Bind the exact prepared file inventory and bytes to the archived maintained
# source and detached upstream pin. The digest recipe is in the evidence note.
manifest = hashlib.sha256()
for entry in sorted(COPY.rglob('*')):
    info = entry.lstat()
    assert not entry.is_symlink() and (entry.is_file() or entry.is_dir())
    assert info.st_uid == os.getuid() and not info.st_mode & 0o022
    assert entry.is_dir() or (info.st_nlink == 1 and entry.suffix != '.pyc')

    if entry.is_file():
        manifest.update(entry.relative_to(COPY).as_posix().encode() + b'\0' + hashlib.sha256(entry.read_bytes()).digest())
assert manifest.hexdigest() == '8078e8fb72e7ab51149df57f34e99ced6e0437f7630662071e29b792b5294208'
discovery = Path(sys.prefix) / 'lib/python3.13/site-packages/googleapiclient/discovery_cache/documents/tasks.v1.json'
assert hashlib.sha256(discovery.read_bytes()).hexdigest() == '904027b4d61bd244d45f9ffaadf8eccf698213bc07c937fbc1556c2040ac1cea'
sys.path.insert(0, str(COPY))
# The private launcher deliberately strips ambient environment and -I ignores
# PYTHONTZPATH. Pin timezone reads inside the prepared venv before dependencies.
TZDATA = Path(sys.prefix) / 'lib/python3.13/site-packages/tzdata/zoneinfo'
assert (TZDATA / 'UTC').is_file()
os.environ.update(TZ='UTC', TZDIR=str(TZDATA), PYTZ_TZDATADIR=str(TZDATA))
import zoneinfo
zoneinfo.reset_tzpath([str(TZDATA)])
import mimetypes
mimetypes.knownfiles = []
mimetypes.init(files=[])
socket.has_ipv6 = False
import httplib2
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


# Independent oracle: do not derive any expected wire metadata from the policy.
TOOL = 'gtasks.tasks_tools.list_tasks'
SCOPES = frozenset({'https://www.googleapis.com/auth/tasks.readonly'})
HOST = 'tasks.googleapis.com'
PATH = '/tasks/v1/lists/offline_List-123/tasks'
TOKEN = 'opaque/+_=:%25?&'
policy = s.ToolSetPolicy((TOOL,))
assert policy.scopes == SCOPES
steps = 0


class Response(http.client.HTTPResponse):
    status, reason = 200, 'synthetic'

    def __init__(self, payload):
        self.fp = None
        self.version = 11
        self.payload = json.dumps(payload).encode()

    def getheaders(self):
        return [('content-type', 'application/json')]

    def read(self, amount=None):
        return self.payload[:amount]


class Connection:
    def __init__(self, host, *args, **kwargs):
        self.host, self.sock = host, None

    def set_debuglevel(self, level):
        pass

    def connect(self):
        self.sock = object()

    def request(self, method, uri, body, headers):
        global steps
        # Count even invalid/replayed requests, without copying any request data.
        append_event(ATTEMPTS, {'event': 'resource_attempt'})
        current = a.current_admission()
        assert current.email == 'fake@example.test' and current.subject == 'subject'
        assert current.granted_scopes == SCOPES | {'openid', 'email'}
        assert headers['authorization'] == 'Bearer ACCESS_SENTINEL'
        assert headers['accept-encoding'] == 'identity'
        assert steps == 0 and MODE in MAX_RESULTS, 'unexpected resource step or replay'
        assert self.host == HOST and method == 'GET' and body is None
        path, sep, query = uri.partition('?')
        want_query = {'maxResults': MAX_RESULTS[MODE], 'alt': 'json', 'showCompleted': 'true',
                      'showDeleted': 'false', 'showHidden': 'false', 'showAssigned': 'false'}
        assert path == PATH and sep == '?' and '#' not in uri
        pairs = parse_qsl(query, keep_blank_values=True, strict_parsing=True)
        assert len(pairs) == len(want_query) and dict(pairs) == want_query
        append_event(EVENTS, {'tool': TOOL, 'origin': 'https://' + HOST, 'method': 'GET',
                              'path': PATH, 'query': want_query, 'body': None})
        steps += 1

    def getresponse(self):
        item = {'id': 'offline-task', 'title': 'Synthetic task',
                'selfLink': 'https://tasks.googleapis.com/tasks/v1/lists/other-list/tasks/other-task',
                'webViewLink': 'https://never-follow.invalid/view',
                'links': [{'type': 'email', 'link': 'https://never-follow.invalid/email'}]}
        items, token = [item], TOKEN
        if MODE == 'empty-first-page':
            items = []
        elif MODE == 'too-many-response-items':
            items.append({'id': 'second-task'})
        elif MODE == 'oversize-response-token':
            token = 'x' * 513
        return Response({'items': items, 'nextPageToken': token})

    def close(self):
        self.sock = None


# Discovery, decorated tool and SingleAttemptHttp remain real.
httplib2.SCHEME_TO_CONNECTION['https'] = Connection
def runtime_reads(event, args):
    if event == 'open' and args[0] in (EVENTS, ATTEMPTS) and args[2] == (os.O_WRONLY | os.O_APPEND | os.O_CLOEXEC):
        return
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

def factory():
    app = create_private_workspace_app(policy)
    assert 'core.server' not in sys.modules and store._global_store is None
    asgi = next(cell.cell_contents for cell in app.__closure__ if hasattr(cell.cell_contents, 'routes'))
    assert {getattr(route, 'path', None) for route in asgi.routes} == {'/mcp'}
    return app
launcher.run_private(factory, required_scopes=SCOPES)
