"""Actual pinned tool + real discovery + synthetic final HTTPS. No fake discovery."""
import asyncio
from contextlib import contextmanager
import http.client
import json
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


def test_exact_ten_tuple_ceiling():
    assert len(TOOLS) == len(s._SINGLE_NAMES) == 10
    assert set(TOOLS) == set(s._SINGLE_NAMES) == set(s.single.DESCRIPTORS)
    removed = 'gsheets.sheets_tools.read_sheet_values'
    with pytest.raises(a.AdmissionDenied):
        s.ToolSetPolicy((removed,))
    with pytest.raises(s.single.Rejected):
        s.single.public_schema(removed)

@pytest.mark.parametrize('tool,args,method,path',CASES)
@pytest.mark.parametrize('status',[401,403,http.client.BadStatusLine('drop')])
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
