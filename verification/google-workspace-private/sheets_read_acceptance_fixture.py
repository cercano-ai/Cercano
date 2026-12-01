"""Offline Sheets read host fixture; explicit capability, not catalog approval."""
import hashlib
import http.client
import json
import os
from pathlib import Path
import re
import socket
import sys
from urllib.parse import parse_qsl

RUNTIME, SOURCE, EVENTS, ATTEMPTS, MODE = sys.argv[1:]
RUNTIME = Path(RUNTIME).resolve(strict=True)
SOURCE = Path(SOURCE).resolve(strict=True)
assert MODE in ('ordinary', 'cell-error', 'malformed-detail', 'invalid-range')
COPY = RUNTIME / 'strict-copy'
assert Path(sys.prefix).resolve() == RUNTIME / 'venv'
assert Path(sys.base_prefix).resolve().is_relative_to(RUNTIME / 'python')
for entry in COPY.rglob('*'):
    info = entry.lstat()
    assert not entry.is_symlink() and (entry.is_file() or entry.is_dir())
    assert info.st_uid == os.getuid() and not info.st_mode & 0o022
    assert entry.is_dir() or (info.st_nlink == 1 and entry.suffix != '.pyc')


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
# Validate each patched source byte before any dependency/upstream import.
# Reconstruct only in memory; never regenerate the shared prepared runtime.
manifest = json.loads((SOURCE / 'patches/upstream_strict.json').read_text())
assert manifest['sha'] == '6df4ad5a9fd1209f1e946c12cdffa64226b5f694'
expected = {}
for name, digest in manifest['files'].items():
    data = (RUNTIME / 'upstream' / name).read_bytes()
    assert hashlib.sha256(data).hexdigest() == digest, 'unpinned source bytes'
    expected[name] = data.decode()
patches = SOURCE / 'patches'
def apply_expected_patch(patch_name):
    patch = (patches / patch_name).read_text()
    name = None
    lines = patch.splitlines(keepends=True)
    i = 0
    while i < len(lines):
        line = lines[i]
        if line.startswith('+++ b/'):
            name = line[6:].strip()
        if line.startswith('@@ '):
            assert name in expected
            match = re.match(r'@@ -[0-9]+(?:,([0-9]+))? \+[0-9]+(?:,([0-9]+))? @@', line)
            assert match
            left, right = int(match[1] or 1), int(match[2] or 1)
            old, new = [], []
            i += 1
            while left or right:
                item = lines[i]
                if item[0] in ' -':
                    old.append(item[1:]); left -= 1
                if item[0] in ' +':
                    new.append(item[1:]); right -= 1
                assert left >= 0 and right >= 0
                i += 1
            old, new = ''.join(old), ''.join(new)
            assert old and expected[name].count(old) == 1, 'nonexact source patch'
            expected[name] = expected[name].replace(old, new, 1)
            continue
        i += 1

for patch in ('upstream_strict.patch', 'gmail_draft.patch', 'calendar_events.patch', 'sheets_read.patch'):
    apply_expected_patch(patch)
for name, digest in {
    'gcalendar/calendar_helpers.py': 'a533ac8a2d72cdf1a574e9446d9950fb9e45132c819dde3043879664a0ff522f',
    'gsheets/sheets_helpers.py': '749763fc2bc4e4fb17ef8f93f2d2a72ee8f31b550a574e2a9d811b59bab46fee',
}.items():
    data = (COPY / name).read_bytes()
    assert hashlib.sha256(data).hexdigest() == digest, 'unpinned rendering helper'
for name, text in expected.items():
    assert (COPY / name).read_bytes() == text.encode(), 'stale patched tool/helper bytes'
package = COPY / 'cercano_google_strict'
strict_files = {p.name for p in SOURCE.glob('policy_*.py')} | {
    'private_admission.py', 'private_launcher.py', 'upstream_strict.py', 'workspace_app.py',
}
assert {p.name for p in package.iterdir()} == strict_files | {'__init__.py'}
for name in strict_files:
    assert (package / name).read_bytes() == (SOURCE / name).read_bytes(), 'stale strict package'
assert (package / '__init__.py').read_bytes() == b''
discovery = Path(sys.prefix) / 'lib/python3.13/site-packages/googleapiclient/discovery_cache/documents/sheets.v4.json'
assert hashlib.sha256(discovery.read_bytes()).hexdigest() == '8b0f38455eba2a0fb9e731b499dcfd59e0f5fe7fa1ef16423d2e4c049f89e45d'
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
TOOL = 'gsheets.sheets_tools.read_sheet_values'
SCOPES = frozenset({'https://www.googleapis.com/auth/spreadsheets.readonly'})
HOST = 'sheets.googleapis.com'
BASE = '/v4/spreadsheets/offline-sheet_1'
RANGE = "'O''Brien ! 月'!B2:C2"
VALUES_PATH = BASE + '/values/%27O%27%27Brien%20%21%20%E6%9C%88%27%21B2%3AC2'
FIELDS = 'sheets(properties(title),data(startRow,startColumn,rowData(values(effectiveValue(errorValue(type,message))))))'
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
        limit = {'ordinary': 1, 'cell-error': 2, 'malformed-detail': 2, 'invalid-range': 0}[MODE]
        assert steps < limit, 'unexpected resource step or replay'
        assert self.host == HOST and method == 'GET' and body is None
        path, sep, query = uri.partition('?')
        want_path, want_query = VALUES_PATH, {'alt': 'json'}
        if steps == 1:
            want_path = BASE
            want_query = {'alt': 'json', 'ranges': RANGE, 'fields': FIELDS, 'includeGridData': 'true'}
        assert path == want_path and sep == '?' and '#' not in uri
        pairs = parse_qsl(query, keep_blank_values=True, strict_parsing=True)
        assert len(pairs) == len(want_query) and dict(pairs) == want_query
        append_event(EVENTS, {'tool': TOOL, 'origin': 'https://' + HOST, 'method': 'GET',
                              'path': want_path, 'query': want_query, 'body': None})
        self.step = steps
        steps += 1

    def getresponse(self):
        if self.step == 0:
            cell = 'https://never-follow.invalid/cell' if MODE == 'ordinary' else '#DIV/0!'
            return Response({'range': RANGE, 'majorDimension': 'ROWS', 'values': [['Synthetic cell', cell]]})
        title = 'Other' if MODE == 'malformed-detail' else "O'Brien ! 月"
        return Response({'sheets': [{'properties': {'title': title}, 'data': [{
            'startRow': 1, 'startColumn': 1, 'rowData': [{'values': [{}, {'effectiveValue': {
                'errorValue': {'type': 'DIVIDE_BY_ZERO', 'message': 'Synthetic zero divisor'},
            }}]}],
        }]}]})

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
