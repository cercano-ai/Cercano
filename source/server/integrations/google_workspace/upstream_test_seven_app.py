"""Actual pinned tool + real discovery + synthetic final HTTPS. No fake discovery."""
import asyncio
from contextlib import contextmanager
import http.client
import json
import ssl
from importlib import import_module
from urllib.parse import urlsplit, parse_qsl

import httplib2
import pytest
from upstream_test_strict import admitted, sentinels, trap
from cercano_google_strict import upstream_strict as s
from cercano_google_strict import private_admission as a

CASES = [
 ('gdrive.drive_tools.search_drive_files', {'query':'offline'}, 'GET', '/drive/v3/files'),
 ('gdocs.docs_tools.inspect_doc_structure', {'document_id':'offline-id'}, 'GET', '/v1/documents/offline-id'),
 ('gdocs.docs_tools.create_doc', {'title':'Offline'}, 'POST', '/v1/documents'),
 ('gdocs.docs_tools.find_and_replace_doc', {'document_id':'offline-id','find_text':'{{TITLE}}','replace_text':'Exact replacement','write_mode':'EDIT'}, 'POST', '/v1/documents/offline-id:batchUpdate'),
 ('gsheets.sheets_tools.get_spreadsheet_info', {'spreadsheet_id':'offline-id'}, 'GET', '/v4/spreadsheets/offline-id'),
 ('gsheets.sheets_tools.create_spreadsheet', {'title':'Offline'}, 'POST', '/v4/spreadsheets'),
 ('gslides.slides_tools.get_presentation', {'presentation_id':'offline-id'}, 'GET', '/v1/presentations/offline-id'),
 ('gslides.slides_tools.create_presentation', {'title':'Offline'}, 'POST', '/v1/presentations'),
 ('gmail.gmail_tools.search_gmail_messages', {'query':'offline'}, 'GET', '/gmail/v1/users/me/messages'),
 ('gmail.gmail_tools.manage_gmail_label', {'action':'create','name':'Offline'}, 'POST', '/gmail/v1/users/me/labels'),
 ('gmail.gmail_tools.send_gmail_message', {'to':'recipient@example.invalid','subject':'Offline','body':'Offline body','include_signature':False}, 'POST', '/gmail/v1/users/me/messages/send'),
]
TOOLS = tuple(c[0] for c in CASES)

@contextmanager
def selected(tool, grants=None):
    policy = s.ToolSetPolicy((tool,))
    with admitted(scopes=policy.scopes if grants is None else grants) as request:
        token = s._policy.set(policy)
        try:
            yield request
        finally:
            s._policy.reset(token)

def call(tool, arguments):
    module, name = tool.rsplit('.',1)
    return asyncio.run(getattr(import_module(module), name)(**arguments))

@pytest.fixture
def wire(monkeypatch):
    calls, outcome, closed = [], [200], []
    payload = {'id':'offline-id','title':'Offline','documentId':'offline-id',
        'spreadsheetId':'offline-id','presentationId':'offline-id','name':'Offline',
        'properties':{'title':'Offline'},'body':{'content':[]}, 'sheets':[], 'slides':[],
        'values':[['Offline']], 'files':[], 'messages':[]}
    class Response(http.client.HTTPResponse):
        def __init__(self):
            self.fp = None
            self.version = 11
        status, reason = 200, 'synthetic'
        def getheaders(self):
            return [('content-type','application/json')]
        def read(self, amount=None):
            return json.dumps(payload).encode()
    class Connection:
        def __init__(self, host, *args, **kwargs):
            self.host, self.sock = host, None
        def set_debuglevel(self, level): pass
        def connect(self): self.sock = object()
        def request(self, method, uri, body, headers):
            calls.append((method,'https://'+self.host+uri,body,dict(headers)))
        def getresponse(self):
            if isinstance(outcome[0], Exception): raise outcome[0]
            response = Response()
            response.status = outcome[0]
            return response
        def close(self):
            closed.append(self.host)
            self.sock = None
    monkeypatch.setitem(httplib2.SCHEME_TO_CONNECTION,'https',Connection)
    return calls, outcome, closed

@pytest.mark.parametrize('tool,args,method,path',CASES)
def test_actual(tool,args,method,path,wire):
    with selected(tool) as request:
        selection = s.single.preflight(tool, args, identity=request.admission.email,
            granted=s.ToolSetPolicy((tool,)).scopes,
            configured_approved=s.ToolSetPolicy((tool,)).scopes)
        result = call(tool,args)
    assert isinstance(result, str)
    assert len(wire[0]) == 1
    actual = wire[0][0]
    c = selection.policy_selected.calls[0]
    u = urlsplit(actual[1])
    assert actual[0] == c.method == method and u.path == c.path == path
    origin = s.single.gmail.ORIGIN if selection.bindings[0].service == 'gmail' else c.origin
    assert u.scheme+'://'+u.netloc == origin and not u.fragment
    expected = {**json.loads(c.query_json), 'alt':'json'}
    expected = {k:str(v).lower() if type(v) is bool else str(v) for k,v in expected.items()}
    pairs = parse_qsl(u.query, keep_blank_values=True, strict_parsing=True)
    assert len(pairs) == len(expected) and dict(pairs) == expected
    body = json.loads(actual[2]) if actual[2] is not None else None
    assert s.single.validate_http(selection, selection.operations[0], method, actual[1], body)
    assert actual[3]['authorization'] == 'Bearer synthetic-test-token'
    assert wire[2]  # ExitStack closed the actual discovery transport.

@pytest.mark.parametrize('tool,args,method,path',CASES)
def test_missing_grants_before_build(tool,args,method,path,monkeypatch):
    import auth.google_auth as ga
    builds = []
    def forbidden(*aa, **kw):
        builds.append((aa, kw))
        trap()
    monkeypatch.setattr(ga,'build_google_service',forbidden)
    # Every literal grant, including each of send's two grants, is mandatory.
    for missing in s.ToolSetPolicy((tool,)).scopes:
        grants = s.ToolSetPolicy((tool,)).scopes - {missing}
        with selected(tool, grants), pytest.raises(Exception, match='private request rejected') as error:
            call(tool,args)
        assert isinstance(error.value, a.AdmissionDenied) or isinstance(error.value.__cause__, a.AdmissionDenied)
        assert builds == []

@pytest.mark.parametrize('tool,args,method,path',CASES)
@pytest.mark.parametrize('key',['service','user_google_email','http','num_retries','fields','unknown'])
def test_injection_before_build(tool,args,method,path,key,monkeypatch):
    import auth.google_auth as ga
    builds = []
    def forbidden(*aa, **kw):
        builds.append((aa, kw))
        trap()
    monkeypatch.setattr(ga,'build_google_service',forbidden)
    with selected(tool), pytest.raises(Exception): call(tool,dict(args,**{key:'injected'}))
    assert builds == []

@pytest.mark.parametrize('tool,change', [
 ('gdrive.drive_tools.search_drive_files', {'file_type':'pdf'}),
 ('gdocs.docs_tools.create_doc', {'content':'nonempty'}),
 ('gdocs.docs_tools.create_doc', {'folder_id':'folder'}),
 ('gsheets.sheets_tools.create_spreadsheet', {'folder_id':'folder'}),
 ('gslides.slides_tools.get_presentation', {'action':'page'}),
 ('gslides.slides_tools.get_presentation', {'raw':True}),
 ('gmail.gmail_tools.search_gmail_messages', {'include_headers':True}),
 ('gmail.gmail_tools.manage_gmail_label', {'action':'delete'}),
 ('gmail.gmail_tools.send_gmail_message', {'include_signature':True}),
 ('gmail.gmail_tools.send_gmail_message', {'attachments':[]}),
 ('gmail.gmail_tools.send_gmail_message', {'reply_all':True}),
 ('gmail.gmail_tools.send_gmail_message', {'body_format':'html'}),
])
def test_unsupported_branch_zero_build(tool, change, monkeypatch):
    import auth.google_auth as ga
    builds = []
    def forbidden(*aa, **kw):
        builds.append((aa, kw))
        trap()
    monkeypatch.setattr(ga, 'build_google_service', forbidden)
    args = next(args for name,args,_,_ in CASES if name == tool)
    with selected(tool), pytest.raises(Exception) as error:
        call(tool, {**args, **change})
    assert isinstance(error.value, a.AdmissionDenied) or isinstance(error.value.__cause__, a.AdmissionDenied)
    assert builds == []


def test_exact_eleven_tuple_ceiling():
    assert len(TOOLS) == len(s._SINGLE_NAMES) == 11
    assert set(TOOLS) == set(s._SINGLE_NAMES) == set(s.single.DESCRIPTORS)
    full_catalog = set(s._RUNTIME) | set(s._SINGLE_NAMES) | {s.draft.TOOL}
    assert s.taskcal.GET_TASK in full_catalog
    assert s.ToolSetPolicy((s.draft.TOOL,)).scopes == s.draft.SCOPES
    assert len(full_catalog) == 18
    assert len(full_catalog - {'gdocs.docs_tools.find_and_replace_doc', s.draft.TOOL}) == 16
    # Sheets read is separately opt-in, not a new single-operation descriptor.
    sheet_read = 'gsheets.sheets_tools.read_sheet_values'
    assert sheet_read not in full_catalog
    assert s.ToolSetPolicy((sheet_read,)).scopes == s.sheet_read.SCOPES
    with pytest.raises(s.single.Rejected):
        s.single.public_schema(sheet_read)

@pytest.mark.parametrize('tool,args,method,path',CASES)
@pytest.mark.parametrize('status',[401,403,http.client.BadStatusLine('drop'),ssl.SSLError('synthetic TLS failure')])
def test_no_replay(tool,args,method,path,status,wire):
    wire[1][0] = status
    with selected(tool), pytest.raises(Exception): call(tool,args)
    assert len(wire[0]) == 1
    assert wire[2]

@pytest.mark.parametrize('tool,args,method,path',CASES)
@pytest.mark.parametrize('change',['expiry','inactive'])
def test_connect_liveness(tool,args,method,path,change,wire,monkeypatch):
    conn = httplib2.SCHEME_TO_CONNECTION['https']
    original = conn.connect
    with selected(tool) as request:
        def connect(self):
            original(self)
            if change == 'expiry': request.owner.now = lambda: request.admission.token_expires_at
            else: request.active = False
        monkeypatch.setattr(conn,'connect',connect)
        with pytest.raises(Exception): call(tool,args)
    assert not wire[0]
    assert wire[2]

@pytest.mark.parametrize('tool,args,method,path',CASES)
@pytest.mark.parametrize('mutation',['body','method','path','query'])
def test_final_transport_reject(tool,args,method,path,mutation,wire,monkeypatch):
    # Mutate the REAL discovery HttpRequest immediately before authorized HTTP.
    import googleapiclient.http as gh
    original = gh.HttpRequest.execute
    def execute(request,*aa,**kw):
        if mutation == 'body': request.body = '{"injected":true}'
        elif mutation == 'method': request.method = 'DELETE'
        elif mutation == 'path': request.uri = request.uri.replace('googleapis.com/','googleapis.com/wrong/')
        else: request.uri += '&injected=true'
        return original(request,*aa,**kw)
    monkeypatch.setattr(gh.HttpRequest,'execute',execute)
    with selected(tool), pytest.raises(Exception): call(tool,args)
    assert not wire[0]


def test_factory_exact_inventory(monkeypatch):
    import fastmcp
    import sys
    before = sys.modules.get('core.server')
    from cercano_google_strict.workspace_app import create_private_workspace_app
    original = fastmcp.FastMCP
    inventories = []
    class Capture(original):
        def http_app(self,*args,**kwargs):
            inventories.append({t.name: t for t in asyncio.run(self.list_tools())})
            return super().http_app(*args,**kwargs)
    monkeypatch.setattr(fastmcp,'FastMCP',Capture)
    for tool in TOOLS:
        create_private_workspace_app(s.ToolSetPolicy((tool,)))
        inventory = inventories[-1]
        name = tool.rsplit('.',1)[1]
        assert set(inventory) == {name}
        assert inventory[name].parameters == s.single.public_schema(tool)
    create_private_workspace_app(s.ToolSetPolicy(TOOLS))
    assert set(inventories[-1]) == {t.rsplit('.',1)[1] for t in TOOLS}
    assert sys.modules.get('core.server') is before  # historical test intentionally imports it

REPLACE = 'gdocs.docs_tools.find_and_replace_doc'
REPLACE_ARGS = dict(document_id='offline-id', find_text='{{TITLE}}',
                    replace_text='Exact é replacement', write_mode='EDIT', match_case=True)

@pytest.mark.parametrize('change', [
    {'document_id':'../other'}, {'find_text':''}, {'replace_text':None},
    {'match_case':1}, {'match_case':'false'}, {'write_mode':'SUGGEST'},
    {'write_mode':'edit'}, {'tab_id':None}, {'tab_id':'tab-1'},
    {'requests':[]}, {'find_text':'\ud800'}, {'replace_text':'é'*16385},
    {'replace_text':'\x00'}, {'write_mode':None},
])
def test_replace_invalid_prebuild(change, monkeypatch, wire):
    import auth.google_auth as ga
    builds = []
    def forbidden(*args, **kwargs):
        builds.append(True)
        trap()
    monkeypatch.setattr(ga, 'build_google_service', forbidden)
    with selected(REPLACE), pytest.raises(Exception):
        call(REPLACE, {**REPLACE_ARGS, **change})
    assert not builds and not wire[0]


def test_replace_requires_explicit_mode(wire):
    args = dict(REPLACE_ARGS)
    del args['write_mode']
    with selected(REPLACE), pytest.raises(Exception): call(REPLACE, args)
    assert not wire[0]


@pytest.mark.parametrize('replacement', ['', 'Exact é replacement'])
def test_replace_exact_body(replacement, wire):
    with selected(REPLACE): call(REPLACE, {**REPLACE_ARGS, 'replace_text':replacement})
    assert json.loads(wire[0][0][2]) == {'requests':[{'replaceAllText':{
        'containsText':{'text':'{{TITLE}}','matchCase':True}, 'replaceText':replacement}}]}


@pytest.mark.parametrize('mutation', ['extra-action','wrong-id','wrong-service','invalid-utf8','oversize'])
def test_replace_final_request_denied(mutation, wire, monkeypatch):
    import googleapiclient.http as gh
    original = gh.HttpRequest.execute
    def execute(request, *args, **kwargs):
        if mutation == 'extra-action':
            body = json.loads(request.body)
            body['requests'].append({'deleteContentRange':{'range':{'startIndex':1,'endIndex':2}}})
            request.body = json.dumps(body)
        elif mutation == 'wrong-id': request.uri = request.uri.replace('offline-id', 'other-id')
        elif mutation == 'wrong-service': request.uri = request.uri.replace('docs.googleapis.com','drive.googleapis.com')
        elif mutation == 'invalid-utf8': request.body = b'\xff'
        else: request.body = ' ' * 262145
        return original(request, *args, **kwargs)
    monkeypatch.setattr(gh.HttpRequest, 'execute', execute)
    with selected(REPLACE), pytest.raises(Exception): call(REPLACE, REPLACE_ARGS)
    assert not wire[0]


def test_replace_factory_mcp(wire):
    from upstream_test_tasks_create_mcp import session, rejected
    async def run():
        async with session(s.ToolSetPolicy((REPLACE,))) as (rpc, _, __):
            listing = (await rpc('tools/list'))['result']['tools']
            assert [t['name'] for t in listing] == ['find_and_replace_doc']
            assert listing[0]['inputSchema'] == s.single.public_schema(REPLACE)
            assert 'suggestions and tab_id are unavailable' in listing[0]['description']
            for change in ({'tab_id':None}, {'write_mode':'SUGGEST'}, {'match_case':1}, {'requests':[]}):
                rejected(await rpc('tools/call', {'name':'find_and_replace_doc',
                    'arguments':{**REPLACE_ARGS, **change}}))
            assert not wire[0]
            result = await rpc('tools/call', {'name':'find_and_replace_doc','arguments':REPLACE_ARGS})
            assert not result['result'].get('isError'), result
    asyncio.run(run())
    assert len(wire[0]) == 1 and wire[2]
    assert json.loads(wire[0][0][2]) == {'requests':[{'replaceAllText':{
        'containsText':{'text':'{{TITLE}}','matchCase':True}, 'replaceText':'Exact é replacement'}}]}


def test_replace_credentials_do_not_escape(wire, monkeypatch):
    captured = []
    original = s.RequestCredentials.__init__
    def init(self):
        original(self)
        captured.append(self)
    monkeypatch.setattr(s.RequestCredentials, '__init__', init)
    with selected(REPLACE): call(REPLACE, REPLACE_ARGS)
    assert captured and wire[2]
    for credential in captured:
        with pytest.raises(a.AdmissionDenied): credential.apply({})
        assert credential.token is None
    assert s._invocation.get() is None
