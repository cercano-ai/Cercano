"""Opt-in offline composition with explicit fixture tool sets; not catalog approval."""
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
GMAIL_DRAFT = '--gmail-draft' in sys.argv
GET_EVENTS = '--get-events' in sys.argv
ISOLATED = GMAIL_DRAFT or GET_EVENTS
if ISOLATED:
    RUNTIME = Path(sys.argv[sys.argv.index('--prepared') + 1]).resolve(strict=True)
    shared = (ROOT / 'scratch/google-upstream-runtime').resolve()
    assert RUNTIME.is_relative_to(ROOT / 'scratch') and not RUNTIME.is_relative_to(shared)
    for directory in (RUNTIME, *(RUNTIME / name for name in ('venv', 'python', 'upstream', 'strict-copy'))):
        assert directory.resolve(strict=True) == directory and directory.is_dir()
        info = directory.stat()
        assert info.st_uid == os.getuid() and not info.st_mode & 0o022
    assert Path(sys.prefix).resolve() == RUNTIME / 'venv'
    assert Path(sys.base_prefix).resolve().is_relative_to(RUNTIME / 'python')
COPY = RUNTIME / 'strict-copy'
if ISOLATED:
    # Imports can touch more than the manifest entries. Do not let an owned
    # top-level directory disguise shared or writable-by-others copy contents.
    for entry in COPY.rglob('*'):
        info = entry.lstat()
        assert not entry.is_symlink() and (entry.is_file() or entry.is_dir())
        assert info.st_uid == os.getuid() and not info.st_mode & 0o022
        assert entry.is_dir() or info.st_nlink == 1
        if GET_EVENTS:
            assert entry.suffix != '.pyc', 'use source-only prepared tool bytes'
# Explicit test-only append journal; never a credential persistence fallback.
EVENTS = sys.argv[sys.argv.index('--events') + 1] if '--events' in sys.argv else None
ATTEMPTS = sys.argv[sys.argv.index('--attempts') + 1] if '--attempts' in sys.argv else None
# Install before dependency/upstream imports: import-time persistence and real
# network must fail too. Runtime read restrictions are separate because Python
# and dependency initialization legitimately read their own installation data.
def import_sentinel(event, args):
    if event == 'open' and args[0] in (EVENTS, ATTEMPTS) and args[2] == (os.O_WRONLY | os.O_APPEND | os.O_CLOEXEC):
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
# Validate each patched source byte before any dependency/upstream import.
# Reconstruct only in memory; never regenerate the shared prepared runtime.
import hashlib
import re
manifest = json.loads((ROOT / 'source/server/integrations/google_workspace/patches/upstream_strict.json').read_text())
assert manifest['sha'] == '6df4ad5a9fd1209f1e946c12cdffa64226b5f694'
expected = {}
for name, digest in manifest['files'].items():
    data = (RUNTIME / 'upstream' / name).read_bytes()
    assert hashlib.sha256(data).hexdigest() == digest, 'unpinned source bytes'
    expected[name] = data.decode()
patches = ROOT / 'source/server/integrations/google_workspace/patches'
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

# The Calendar mode uses the current three-patch preparation; retain the
# historical verification path for the other selections.
apply_expected_patch('upstream_strict.patch')
apply_expected_patch('gmail_draft.patch')
if GET_EVENTS:
    apply_expected_patch('calendar_events.patch')
    # Rendering helper is unchanged upstream and not in the patch manifest.
    helper = 'gcalendar/calendar_helpers.py'
    data = (RUNTIME / 'upstream' / helper).read_bytes()
    assert hashlib.sha256(data).hexdigest() == 'a533ac8a2d72cdf1a574e9446d9950fb9e45132c819dde3043879664a0ff522f'
    expected[helper] = data.decode()
for name, data in expected.items():
    if ISOLATED:
        assert (COPY / name).resolve(strict=True).is_relative_to(COPY)
    assert (COPY / name).read_bytes() == data.encode(), 'stale patched tool/helper bytes'
strict_files = ('private_admission.py', 'private_launcher.py', 'upstream_strict.py',
             'workspace_app.py', 'policy_tasks_calendar.py', 'policy_documents.py',
             'policy_gmail.py', 'policy_single_operation.py', 'policy_drive_metadata.py',
             'policy_sheets_add.py', 'policy_gmail_draft.py')
if GET_EVENTS:
    strict_files += ('policy_calendar_events.py',)
if ISOLATED:
    for name in (*strict_files, '__init__.py'):
        assert (COPY / 'cercano_google_strict' / name).resolve(strict=True).is_relative_to(COPY)
for name in strict_files:
    assert (COPY / 'cercano_google_strict' / name).read_bytes() == (ROOT / 'source/server/integrations/google_workspace' / name).read_bytes(), 'stale strict package'
assert (COPY / 'cercano_google_strict' / '__init__.py').read_bytes() == b'', 'stale package initializer'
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


# Legacy matrix only: Drive is read-only and Sheets values are not admitted.
CASES = json.loads(r'''
[
  {
    "tool": "gtasks.tasks_tools.list_task_lists",
    "args": {},
    "method": "GET",
    "origin": "https://tasks.googleapis.com",
    "path": "/tasks/v1/users/@me/lists",
    "scopes": [
      "https://www.googleapis.com/auth/tasks.readonly"
    ],
    "query": {
      "maxResults": "1000",
      "alt": "json"
    },
    "body": null
  },
  {
    "tool": "gtasks.tasks_tools.get_task_list",
    "args": {
      "task_list_id": "offline-id"
    },
    "method": "GET",
    "origin": "https://tasks.googleapis.com",
    "path": "/tasks/v1/users/@me/lists/offline-id",
    "scopes": [
      "https://www.googleapis.com/auth/tasks.readonly"
    ],
    "query": {
      "alt": "json"
    },
    "body": null
  },
  {
    "tool": "gtasks.tasks_tools.manage_task_list",
    "args": {
      "action": "create",
      "title": "Offline list"
    },
    "method": "POST",
    "origin": "https://tasks.googleapis.com",
    "path": "/tasks/v1/users/@me/lists",
    "scopes": [
      "https://www.googleapis.com/auth/tasks"
    ],
    "query": {
      "alt": "json"
    },
    "body": {
      "title": "Offline list"
    }
  },
  {
    "tool": "gcalendar.calendar_tools.list_calendars",
    "args": {},
    "method": "GET",
    "origin": "https://www.googleapis.com",
    "path": "/calendar/v3/users/me/calendarList",
    "scopes": [
      "https://www.googleapis.com/auth/calendar.readonly"
    ],
    "query": {
      "alt": "json"
    },
    "body": null
  },
  {
    "tool": "gcalendar.calendar_tools.manage_calendar",
    "args": {
      "action": "create",
      "summary": "Offline list"
    },
    "method": "POST",
    "origin": "https://www.googleapis.com",
    "path": "/calendar/v3/calendars",
    "scopes": [
      "https://www.googleapis.com/auth/calendar"
    ],
    "query": {
      "alt": "json"
    },
    "body": {
      "summary": "Offline list"
    }
  },
  {
    "tool": "gdrive.drive_tools.search_drive_files",
    "args": {
      "query": "offline"
    },
    "method": "GET",
    "origin": "https://www.googleapis.com",
    "path": "/drive/v3/files",
    "scopes": [
      "https://www.googleapis.com/auth/drive.readonly"
    ],
    "query": {
      "q": "(fullText contains 'offline') and trashed=false",
      "pageSize": "10",
      "fields": "nextPageToken, incompleteSearch, files(id, name, mimeType, webViewLink, iconLink, modifiedTime, createdTime, size, driveId, lastModifyingUser(displayName, emailAddress), permissions(id, type, role))",
      "supportsAllDrives": "true",
      "includeItemsFromAllDrives": "true",
      "corpora": "allDrives",
      "alt": "json"
    },
    "body": null
  },
  {
    "tool": "gdocs.docs_tools.inspect_doc_structure",
    "args": {
      "document_id": "offline-id"
    },
    "method": "GET",
    "origin": "https://docs.googleapis.com",
    "path": "/v1/documents/offline-id",
    "scopes": [
      "https://www.googleapis.com/auth/documents.readonly"
    ],
    "query": {
      "includeTabsContent": "true",
      "fields": "title,tabs(tabProperties,childTabs,documentTab(documentStyle,namedRanges,headers,footers,body(content(startIndex,endIndex,paragraph(elements(startIndex,endIndex,textRun/content),paragraphStyle,bullet,positionedObjectIds,suggestedPositionedObjectIds),table(tableRows/tableCells(startIndex,endIndex,content),tableStyle),sectionBreak/sectionStyle,tableOfContents))))",
      "alt": "json"
    },
    "body": null
  },
  {
    "tool": "gdocs.docs_tools.create_doc",
    "args": {
      "title": "Offline"
    },
    "method": "POST",
    "origin": "https://docs.googleapis.com",
    "path": "/v1/documents",
    "scopes": [
      "https://www.googleapis.com/auth/documents"
    ],
    "query": {
      "alt": "json"
    },
    "body": {
      "title": "Offline"
    }
  },
  {
    "tool": "gsheets.sheets_tools.get_spreadsheet_info",
    "args": {
      "spreadsheet_id": "offline-id"
    },
    "method": "GET",
    "origin": "https://sheets.googleapis.com",
    "path": "/v4/spreadsheets/offline-id",
    "scopes": [
      "https://www.googleapis.com/auth/spreadsheets.readonly"
    ],
    "query": {
      "fields": "spreadsheetId,properties(title,locale),sheets(properties(title,sheetId,gridProperties(rowCount,columnCount)),conditionalFormats)",
      "alt": "json"
    },
    "body": null
  },
  {
    "tool": "gsheets.sheets_tools.create_spreadsheet",
    "args": {
      "title": "Offline"
    },
    "method": "POST",
    "origin": "https://sheets.googleapis.com",
    "path": "/v4/spreadsheets",
    "scopes": [
      "https://www.googleapis.com/auth/spreadsheets"
    ],
    "query": {
      "fields": "spreadsheetId,spreadsheetUrl,properties(title,locale)",
      "alt": "json"
    },
    "body": {
      "properties": {
        "title": "Offline"
      }
    }
  },
  {
    "tool": "gslides.slides_tools.get_presentation",
    "args": {
      "presentation_id": "offline-id"
    },
    "method": "GET",
    "origin": "https://slides.googleapis.com",
    "path": "/v1/presentations/offline-id",
    "scopes": [
      "https://www.googleapis.com/auth/presentations.readonly"
    ],
    "query": {
      "alt": "json"
    },
    "body": null
  },
  {
    "tool": "gslides.slides_tools.create_presentation",
    "args": {
      "title": "Offline"
    },
    "method": "POST",
    "origin": "https://slides.googleapis.com",
    "path": "/v1/presentations",
    "scopes": [
      "https://www.googleapis.com/auth/presentations"
    ],
    "query": {
      "alt": "json"
    },
    "body": {
      "title": "Offline"
    }
  },
  {
    "tool": "gmail.gmail_tools.search_gmail_messages",
    "args": {
      "query": "offline"
    },
    "method": "GET",
    "origin": "https://gmail.googleapis.com",
    "path": "/gmail/v1/users/me/messages",
    "scopes": [
      "https://www.googleapis.com/auth/gmail.readonly"
    ],
    "query": {
      "q": "offline",
      "maxResults": "10",
      "alt": "json"
    },
    "body": null
  },
  {
    "tool": "gmail.gmail_tools.manage_gmail_label",
    "args": {
      "action": "create",
      "name": "Offline"
    },
    "method": "POST",
    "origin": "https://gmail.googleapis.com",
    "path": "/gmail/v1/users/me/labels",
    "scopes": [
      "https://www.googleapis.com/auth/gmail.labels"
    ],
    "query": {
      "alt": "json"
    },
    "body": {
      "name": "Offline",
      "labelListVisibility": "labelShow",
      "messageListVisibility": "show"
    }
  },
  {
    "tool": "gmail.gmail_tools.send_gmail_message",
    "args": {
      "to": "recipient@example.invalid",
      "subject": "Offline",
      "body": "Offline body",
      "include_signature": false
    },
    "method": "POST",
    "origin": "https://gmail.googleapis.com",
    "path": "/gmail/v1/users/me/messages/send",
    "scopes": [
      "https://www.googleapis.com/auth/gmail.readonly",
      "https://www.googleapis.com/auth/gmail.send"
    ],
    "query": {
      "alt": "json"
    },
    "body": {
      "from": "fake@example.test",
      "to": "recipient@example.invalid",
      "subject": "Offline",
      "text": "Offline body"
    }
  }
]
''' )

# Keep the original fifteen tuples exact despite the new runtime capability.
assert len(CASES) == 15
assert {c['tool'] for c in CASES} == (set(s._RUNTIME) | set(s._SINGLE)) - {
    'gdocs.docs_tools.find_and_replace_doc', 'gtasks.tasks_tools.get_task',
}
if '--docs-replace' in sys.argv:
    CASES = [{
        'tool': 'gdocs.docs_tools.find_and_replace_doc',
        'args': {'document_id': 'offline-id', 'find_text': '{{OFFLINE}}',
                 'replace_text': 'Synthetic replacement', 'match_case': True, 'write_mode': 'EDIT'},
        'method': 'POST', 'origin': 'https://docs.googleapis.com',
        'path': '/v1/documents/offline-id:batchUpdate',
        'scopes': ['https://www.googleapis.com/auth/documents'],
        'query': {'alt': 'json'},
        'body': {'requests': [{'replaceAllText': {
            'containsText': {'text': '{{OFFLINE}}', 'matchCase': True},
            'replaceText': 'Synthetic replacement'}}]},
    }]
DRIVE_MODE = next((mode for mode in ('drive-success', 'drive-get-failure', 'drive-ambiguous-patch')
                   if '--' + mode in sys.argv), None)
DRIVE_TOOL = 'gdrive.drive_tools.update_drive_file'
DRIVE_SCOPE = 'https://www.googleapis.com/auth/drive.file'
SHEETS_ADD = '--sheets-add' in sys.argv
GET_TASK = '--get-task' in sys.argv
if DRIVE_MODE or SHEETS_ADD or GET_TASK or ISOLATED:
    assert EVENTS is not None and ATTEMPTS is not None and EVENTS != ATTEMPTS
if GET_TASK:
    assert not DRIVE_MODE and not SHEETS_ADD and '--docs-replace' not in sys.argv
    CASES = [{
        'tool': 'gtasks.tasks_tools.get_task',
        'method': 'GET', 'origin': 'https://tasks.googleapis.com',
        'path': '/tasks/v1/lists/offline-list_1/tasks/offline-task_2',
        'scopes': ['https://www.googleapis.com/auth/tasks.readonly'],
        'query': {'alt': 'json'}, 'body': None,
    }]
if SHEETS_ADD:
    assert not DRIVE_MODE and '--docs-replace' not in sys.argv
    # Independent wire oracle: neither preflight nor policy-derived kwargs/body.
    CASES = [{
        'tool': 'gsheets.sheets_tools.create_sheet',
        'method': 'POST', 'origin': 'https://sheets.googleapis.com',
        'path': '/v4/spreadsheets/offline-sheet:batchUpdate',
        'scopes': ['https://www.googleapis.com/auth/spreadsheets'],
        'query': {'alt': 'json'},
        'body': {'requests': [{'addSheet': {'properties': {'title': ' Offline café '}}}]},
    }]
if GMAIL_DRAFT:
    assert not (DRIVE_MODE or GET_TASK or SHEETS_ADD or '--docs-replace' in sys.argv)
    CASES = [{
        'tool': 'gmail.gmail_tools.draft_gmail_message',
        'method': 'POST', 'origin': 'https://gmail.googleapis.com',
        'path': '/gmail/v1/users/me/drafts', 'query': {'alt': 'json'},
        'scopes': ['https://www.googleapis.com/auth/gmail.compose'],
        'body': {'from': 'fake@example.test', 'subject': 'Offline draft café',
                 'text': 'Hello <world> & café\nAnother line',
                 'html': '<div dir="ltr"><div>Hello &lt;world&gt; &amp; café</div><div>Another line</div></div>'},
    }]
if GET_EVENTS:
    assert not (DRIVE_MODE or GET_TASK or SHEETS_ADD or GMAIL_DRAFT or '--docs-replace' in sys.argv)
    CASES = [{
        'tool': 'gcalendar.calendar_tools.get_events',
        'method': 'GET', 'origin': 'https://www.googleapis.com',
        'path': '/calendar/v3/calendars/offline-calendar%40example.invalid/events',
        'scopes': ['https://www.googleapis.com/auth/calendar.readonly'],
        'query': {'timeMin': '2030-05-06T00:00:00Z', 'timeMax': '2030-05-07T00:00:00Z',
                  'maxResults': '2', 'singleEvents': 'true', 'orderBy': 'startTime', 'alt': 'json'},
        'body': None,
    }]
TOOLS = (DRIVE_TOOL,) if DRIVE_MODE else tuple(case['tool'] for case in CASES)
assert 'gsheets.sheets_tools.read_sheet_values' not in TOOLS
# Fixture-only explicit capability. This is NOT catalog/default approval.
policy = s.ToolSetPolicy(TOOLS)
SCOPES = (frozenset({DRIVE_SCOPE}) if DRIVE_MODE else
          frozenset(scope for case in CASES for scope in case['scopes']))
assert policy.scopes == SCOPES
calls = set()
from urllib.parse import parse_qsl
from email import policy as email_policy
from email.parser import BytesParser
import base64

def append_event(path, record):
    fd = os.open(path, os.O_WRONLY | os.O_APPEND | os.O_CLOEXEC)
    try:
        data = (json.dumps(record, sort_keys=True) + '\n').encode()
        assert os.write(fd, data) == len(data)
    finally:
        os.close(fd)

def network(host, method, uri, body, headers):
    current = a.current_admission()
    assert current.email == 'fake@example.test' and current.subject == 'subject'
    assert current.granted_scopes == SCOPES | {'openid', 'email'}
    assert headers['authorization'] == 'Bearer ACCESS_SENTINEL'
    target = urlsplit('https://' + host + uri)
    matches = [c for c in CASES if (c['method'], c['origin'], c['path']) ==
               (method, target.scheme + '://' + target.netloc, target.path)]
    assert len(matches) == 1
    case = matches[0]
    pairs = parse_qsl(target.query, keep_blank_values=True, strict_parsing=True)
    assert len(pairs) == len(case['query']) and dict(pairs) == case['query']
    assert not target.fragment
    s.check_destination(method, 'https://' + host + uri)
    if GET_EVENTS or case['tool'] == 'gtasks.tasks_tools.get_task':
        assert body is None  # A JSON null payload is not a bodyless GET.
    decoded = json.loads(body) if body is not None else None
    if case['tool'].endswith('.send_gmail_message'):
        assert set(decoded) == {'raw'}
        mime = BytesParser(policy=email_policy.default).parsebytes(base64.urlsafe_b64decode(decoded['raw']))
        # Plain compose intentionally produces pinned multipart/alternative:
        # validate BOTH decoded parts and the exact header envelope, not merely
        # a permissive text extraction that could hide attachments or HTML.
        selected = s.single.preflight(case['tool'], case['args'],
            identity=current.email, granted=SCOPES, configured_approved=SCOPES)
        assert s.single.validate_http(selected, selected.operations[0], method,
                                      'https://' + host + uri, decoded)
        assert not mime.defects and mime.get_content_type() == 'multipart/alternative'
        parts = list(mime.iter_parts())
        assert len(parts) == 2
        decoded = {'from':str(mime['From']), 'to':str(mime['To']), 'subject':str(mime['Subject']),
                   'text':parts[0].get_payload(decode=True).decode('utf-8')}
    if case['tool'] == 'gmail.gmail_tools.draft_gmail_message':
        # Independent wire oracle: no calls to the draft policy or body builders.
        assert headers['content-type'] == 'application/json'
        assert set(decoded) == {'message'} and set(decoded['message']) == {'raw'}
        raw = decoded['message']['raw']
        data = base64.urlsafe_b64decode(raw)
        assert base64.urlsafe_b64encode(data).decode('ascii') == raw
        mime = BytesParser(policy=email_policy.default).parsebytes(data)
        assert not mime.defects and mime.get_content_type() == 'multipart/alternative'
        # Exact header multiset excludes recipients (including Bcc), duplicates,
        # sender aliases, and any extra envelope fields.
        assert sorted(k.lower() for k in mime.keys()) == ['content-type', 'from', 'mime-version', 'subject']
        assert mime['mime-version'] == '1.0' and all(not h.defects for h in mime.values())
        sender = mime['From']
        assert len(sender.addresses) == 1 and sender.addresses[0].addr_spec == case['body']['from']
        assert not sender.addresses[0].display_name
        plain, html = mime.iter_parts()
        for part, content_type in ((plain, 'text/plain'), (html, 'text/html')):
            # No nested address headers, attachments, or extra part metadata.
            assert sorted(k.lower() for k in part.keys()) == ['content-transfer-encoding', 'content-type']
            assert part.get_content_type() == content_type and part.get_filename() is None
            assert all(not h.defects for h in part.values())
        decoded = {'from': str(sender), 'subject': str(mime['Subject']),
                   'text': plain.get_content().replace('\r\n', '\n'), 'html': html.get_content()}
        assert not plain.defects and not html.defects  # decoding can add defects
    assert decoded == case['body']
    assert case['tool'] not in calls, 'resource action replayed'
    calls.add(case['tool'])
    # No bearer/token/admission fields are ever journaled.
    append_event(EVENTS, {'tool': case['tool'], 'method': method,
                          'origin': target.scheme + '://' + target.netloc,
                          'path': target.path, 'query': dict(pairs), 'body': decoded})

PAYLOAD = {'id':'offline-id', 'title':'Offline', 'summary':'Offline list',
           'documentId':'offline-id', 'spreadsheetId':'offline-id', 'presentationId':'offline-id',
           'name':'Offline', 'properties':{'title':'Offline'}, 'body':{'content':[]},
           'sheets':[], 'slides':[], 'files':[], 'messages':[], 'items':[],
           'spreadsheetUrl':'https://sheets.google.com/offline-id'}
if '--docs-replace' in sys.argv:
    PAYLOAD = {'documentId': 'offline-id', 'replies': [{'replaceAllText': {'occurrencesChanged': 1}}]}
if SHEETS_ADD:
    PAYLOAD = {'spreadsheetId': 'offline-sheet', 'replies': [
        {'addSheet': {'properties': {'sheetId': 12345, 'title': ' Offline café '}}}]}
if GET_TASK:
    PAYLOAD = {'id': 'offline-task_2', 'title': 'Synthetic task', 'notes': 'Offline task notes',
               'selfLink': 'https://tasks.googleapis.com/tasks/v1/lists/other-list/tasks/other-task',
               'webViewLink': 'https://never-follow.invalid/view'}

if GMAIL_DRAFT:
    PAYLOAD = {'id': 'offline-draft'}

if GET_EVENTS:
    PAYLOAD = {'nextPageToken': 'offline-next_2=', 'items': [{
        'id': 'offline-event_1', 'summary': 'Synthetic planning session',
        'start': {'dateTime': '2030-05-06T10:00:00Z'},
        'end': {'dateTime': '2030-05-06T11:00:00Z'},
        'htmlLink': 'https://www.googleapis.com/calendar/v3/calendars/other/events/other',
        'hangoutLink': 'https://never-follow.invalid/meeting',
    }]}

class SyntheticResponse(http.client.HTTPResponse):
    status, reason = 200, 'synthetic'
    def __init__(self):
        self.fp = None
        self.version = 11
    def getheaders(self): return [('content-type','application/json')]
    def read(self, amount=None): return json.dumps(PAYLOAD).encode()
class SyntheticConnection:
    def __init__(self, host, *args, **kwargs):
        # Validate the host in network(), after request() counts the attempt.
        self.host, self.sock = host, None
    def set_debuglevel(self, level): pass
    def connect(self): self.sock = object()
    def request(self, method, uri, body, headers):
        # Count entry BEFORE validation/replay rejection. Fixed metadata only:
        # no headers, URI, body, identity, tokens, or exception text. This is an
        # attempted send, NOT a validated action or a successful response.
        if ATTEMPTS is not None:
            append_event(ATTEMPTS, {'event': 'resource_attempt'})
        network(self.host, method, uri, body, headers)
    def getresponse(self):
        if '--ambiguous' in sys.argv:
            raise http.client.BadStatusLine('synthetic post-dispatch drop')
        return SyntheticResponse()
    def close(self): self.sock = None
# Independent expected wire shape, not derived from the policy being tested.
DRIVE_PATH = '/drive/v3/files/offline-shortcut'
DRIVE_FIELDS = ('name, description, mimeType, parents, starred, trashed, webViewLink, '
                'writersCanShare, copyRequiresWriterPermission, properties')
DRIVE_PATCH = {'name': 'Renamed shortcut', 'description': 'Synthetic shortcut description'}

class DriveResponse(SyntheticResponse):
    def __init__(self, status, payload):
        super().__init__()
        self.status, self.payload = status, json.dumps(payload).encode()
    def read(self, amount=None): return self.payload[:amount]

class DriveConnection(SyntheticConnection):
    def __init__(self, host, *args, **kwargs):
        self.host, self.sock = host, None

    def request(self, method, uri, body, headers):
        # Ordered, safe accounting BEFORE validating even the method or step.
        # An unexpected method is classified, never copied from the request.
        append_event(ATTEMPTS, {'event': 'resource_attempt',
                                'method': method if method in ('GET', 'PATCH') else 'OTHER'})
        current = a.current_admission()
        assert current.email == 'fake@example.test' and current.subject == 'subject'
        assert current.granted_scopes == {DRIVE_SCOPE, 'openid', 'email'}
        assert headers['authorization'] == 'Bearer ACCESS_SENTINEL'
        assert self.host == 'www.googleapis.com'
        base, sep, query = uri.partition('?')
        assert base == DRIVE_PATH and sep == '?' and '#' not in uri
        step = len(calls)
        methods = ('GET',) if DRIVE_MODE == 'drive-get-failure' else ('GET', 'PATCH')
        assert step < len(methods) and method == methods[step], 'unexpected Drive step or replay'
        fields = ('id, mimeType, parents, shortcutDetails(targetId, targetMimeType), ' if step == 0 else 'id, ') + DRIVE_FIELDS
        wanted_query = {'supportsAllDrives': 'true', 'alt': 'json', 'fields': fields}
        pairs = parse_qsl(query, keep_blank_values=True, strict_parsing=True)
        assert len(pairs) == len(wanted_query) and dict(pairs) == wanted_query
        wanted_body = None if step == 0 else DRIVE_PATCH
        assert (body is None if step == 0 else json.loads(body) == wanted_body)
        s.check_destination(method, 'https://' + self.host + uri)
        append_event(EVENTS, {'tool': DRIVE_TOOL, 'method': methods[step],
                              'origin': 'https://www.googleapis.com', 'path': DRIVE_PATH,
                              'query': wanted_query, 'body': wanted_body})
        calls.add(methods[step])
        self.step = step

    def getresponse(self):
        if self.step == 0:
            if DRIVE_MODE == 'drive-get-failure':
                return DriveResponse(403, {'error': {'message': 'synthetic GET refused'}})
            # The file is the shortcut itself; its target must not be read or edited.
            return DriveResponse(200, {'id': 'offline-shortcut', 'name': 'Old shortcut',
                                       'mimeType': 'application/vnd.google-apps.shortcut',
                                       'shortcutDetails': {'targetId': 'offline-other-target',
                                                           'targetMimeType': 'text/plain'}})
        if DRIVE_MODE == 'drive-ambiguous-patch':
            raise http.client.BadStatusLine('synthetic post-PATCH response loss')
        return DriveResponse(200, {'id': 'offline-shortcut', **DRIVE_PATCH})

# Only the final HTTPS seam changes; discovery, decorated tools and the real
# SingleAttemptHttp.request/_conn_request remain intact.
httplib2.SCHEME_TO_CONNECTION['https'] = DriveConnection if DRIVE_MODE else SyntheticConnection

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
