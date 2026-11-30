"""Actual pinned decorated functions and discovery; only final socket is synthetic."""
import asyncio
import json
import httplib2
from contextlib import contextmanager
import pytest
from upstream_test_tasks_create import wire
from upstream_test_strict import admitted, sentinels, trap
from cercano_google_strict import upstream_strict as s
from cercano_google_strict import private_admission as a

TOOLS = tuple(s._RUNTIME)

CASES = [
    (TOOLS[0], {}, 'GET', '/tasks/v1/users/@me/lists'),
    (TOOLS[1], {'task_list_id':'offline-id'}, 'GET', '/tasks/v1/users/@me/lists/offline-id'),
    (TOOLS[2], {'action':'create','title':'Offline list'}, 'POST', '/tasks/v1/users/@me/lists'),
    (TOOLS[3], {}, 'GET', '/calendar/v3/users/me/calendarList'),
    (TOOLS[4], {'action':'create','summary':'Offline list'}, 'POST', '/calendar/v3/calendars'),
]

@contextmanager
def selected():
    policy = s.ToolSetPolicy(TOOLS)
    with admitted(scopes=policy.scopes) as request:
        token = s._policy.set(policy)
        try:
            yield request
        finally:
            s._policy.reset(token)

def call(tool, arguments):
    from importlib import import_module
    module, name = tool.rsplit('.', 1)
    return asyncio.run(getattr(import_module(module), name)(**arguments))

@pytest.mark.parametrize('tool,arguments,method,path', CASES)
def test_actual(tool, arguments, method, path, wire):
    from importlib import import_module
    module, name = tool.rsplit('.',1)
    fn = getattr(import_module(module),name)
    policy = s.ToolSetPolicy(TOOLS)
    with admitted(scopes=policy.scopes):
        token=s._policy.set(policy)
        try:
            asyncio.run(fn(**arguments))
        finally:
            s._policy.reset(token)
    assert len(wire[0]) == 1
    assert wire[0][0][0] == method
    assert path+'?' in wire[0][0][1]
    assert wire[0][0][3]['authorization'] == 'Bearer synthetic-test-token'
    if method == 'POST':
        field = 'summary' if 'calendar' in tool else 'title'
        assert json.loads(wire[0][0][2]) == {field: 'Offline list'}

@pytest.mark.parametrize('tool,args', [(TOOLS[4], {'action':'share'}), (TOOLS[2], {'action':'delete'}), (TOOLS[3], {'user_google_email':'forged'})])
def test_reject_before_construction(tool,args,monkeypatch):
    from importlib import import_module
    import auth.google_auth as ga
    monkeypatch.setattr(ga,'build_google_service',trap)
    module,name=tool.rsplit('.',1)
    with admitted(scopes=s.ToolSetPolicy(TOOLS).scopes):
        token=s._policy.set(s.ToolSetPolicy(TOOLS))
        try:
            with pytest.raises(Exception):
                asyncio.run(getattr(import_module(module),name)(**args))
        finally:
            s._policy.reset(token)

@pytest.mark.parametrize('tool,arguments,method,path', CASES)
@pytest.mark.parametrize('change', ['expire', 'inactive'])
def test_post_connect_liveness(monkeypatch, wire, tool, arguments, method, path, change):
    connection = httplib2.SCHEME_TO_CONNECTION['https']
    original = connection.connect
    connects = []
    with selected() as request:
        def connect(conn):
            connects.append(True)
            original(conn)
            if change == 'expire':
                request.owner.now = lambda: request.admission.token_expires_at
            else:
                request.active = False
        monkeypatch.setattr(connection, 'connect', connect)
        with pytest.raises(Exception):
            call(tool, arguments)
    assert wire[0] == []
    assert connects == [True]

@pytest.mark.parametrize('tool,arguments,method,path', CASES)
def test_ssl_failure_never_replays(monkeypatch, wire, tool, arguments, method, path):
    import ssl
    connection = httplib2.SCHEME_TO_CONNECTION['https']
    original = connection.request
    def fail(conn, *args, **kwargs):
        original(conn, *args, **kwargs)
        raise ssl.SSLError('synthetic ambiguous outcome')
    monkeypatch.setattr(connection, 'request', fail)
    with selected():
        try:
            call(tool, arguments)
        except Exception:
            pass  # Upstream Calendar may turn errors into text; never replay.
    assert len(wire[0]) == 1


def test_factory_exact_inventory(monkeypatch):
    import fastmcp
    from cercano_google_strict.workspace_app import create_private_workspace_app
    original = fastmcp.FastMCP.add_tool
    tools = []
    def record(server, tool):
        tools.append(tool)
        return original(server, tool)
    monkeypatch.setattr(fastmcp.FastMCP, 'add_tool', record)
    create_private_workspace_app(s.ToolSetPolicy(TOOLS))
    assert {tool.name for tool in tools} == {t.rsplit('.',1)[1] for t in TOOLS}
    for tool in tools:
        assert 'user_google_email' not in tool.parameters['properties']
        if tool.name in ('manage_task_list', 'manage_calendar'):
            assert tool.parameters['properties']['action']['const'] == 'create'
            assert tool.parameters['additionalProperties'] is False


@pytest.mark.parametrize('tool,arguments,method,path', CASES)
def test_missing_exact_grant_before_builder(monkeypatch, tool, arguments, method, path):
    import auth.google_auth as ga
    monkeypatch.setattr(ga, 'build_google_service', trap)
    with admitted(scopes=frozenset()):
        token = s._policy.set(s.ToolSetPolicy(TOOLS))
        try:
            with pytest.raises(Exception):
                call(tool, arguments)
        finally:
            s._policy.reset(token)

@pytest.mark.parametrize('tool,arguments,method,path', CASES)
@pytest.mark.parametrize('status', [401, 403, 302])
def test_http_failure_never_replays(wire, tool, arguments, method, path, status):
    wire[1][0] = status
    with selected():
        try:
            call(tool, arguments)
        except Exception:
            pass
    assert len(wire[0]) == 1


@pytest.mark.parametrize('index', [0, 3])
@pytest.mark.parametrize('token', ['has space', 'a+b/c==', 'a%20b', 'é😀', 'a&key=x?quotaUser=y', 'a\tb\nc\r'])
def test_discovery_page_token_exact(index, token, wire):
    from urllib.parse import parse_qsl, urlsplit
    with selected():
        call(TOOLS[index], {'page_token': token})
    assert len(wire[0]) == 1
    pairs = parse_qsl(urlsplit(wire[0][0][1]).query, keep_blank_values=True)
    assert dict(pairs)['pageToken'] == token
    assert len(pairs) == len(dict(pairs))
    assert not {'key', 'quotaUser', 'access_token'} & dict(pairs).keys()


@pytest.mark.parametrize('suffix', ['&pageToken=has+space', '&key=x', '&quotaUser=x', '&access_token=x'])
@pytest.mark.parametrize('index', [0, 3])
def test_token_transport_rejects_injection(index, suffix):
    from cercano_google_strict import policy_tasks_calendar as p
    selected = p.preflight(TOOLS[index], {'page_token': 'has space'})
    op = selected.operations[0]
    base = ('https://tasks.googleapis.com/tasks/v1/users/@me/lists?maxResults=1000&'
            if index == 0 else 'https://www.googleapis.com/calendar/v3/users/me/calendarList?')
    url = base + 'pageToken=has+space&alt=json'
    p.validate_http(selected, op, 'GET', url)
    p.validate_http(selected, op, 'GET', url.replace('+', '%20'))
    with pytest.raises(p.Rejected):
        p.validate_http(selected, op, 'GET', url + suffix)


@pytest.mark.parametrize('kind', ['controls', 'description_controls', 'empty_zone', 'empty_description', 'large', 'boundary', 'over_boundary', 'escaped'])
def test_toolset_mcp_semantic_calendar_contract(kind, wire, monkeypatch):
    import jsonschema
    import auth.google_auth as ga
    from upstream_test_tasks_create_mcp import session, rejected
    builds = []
    original = ga.build_google_service
    def record(*args, **kwargs):
        builds.append(True)
        return original(*args, **kwargs)
    monkeypatch.setattr(ga, 'build_google_service', record)
    args = {'action': 'create', 'summary': 'x'}
    if kind == 'controls': args['summary'] = 'bad\x01'
    if kind == 'description_controls': args['description'] = 'bad\x01'
    if kind == 'empty_description': args['description'] = ''
    if kind == 'empty_zone': args['timezone'] = ''
    if kind == 'large': args['description'] = 'é' * 8192
    if kind in ('boundary', 'over_boundary'):
        # Entire ASCII-escaped discovery body is exactly 16384 or 16385 bytes.
        overhead = len(json.dumps({'summary':'x', 'description':''}))
        available = 16384 - overhead
        args['description'] = 'é' * (available // 6) + 'x' * (available % 6 + (kind == 'over_boundary'))
    if kind == 'escaped': args['description'] = 'é😀"\\\t\n\r'
    success = kind in ('boundary', 'escaped')
    async def run():
        async with session(s.ToolSetPolicy(TOOLS)) as (rpc, _, __):
            tools = (await rpc('tools/list'))['result']['tools']
            assert {t['name'] for t in tools} == {t.rsplit('.',1)[1] for t in TOOLS}
            tool = next(t for t in tools if t['name'] == 'manage_calendar')
            assert '16384' in tool['description'] and 'ZoneInfo' in tool['description']
            if kind in ('controls', 'description_controls', 'empty_zone', 'empty_description'):
                with pytest.raises(jsonschema.ValidationError):
                    jsonschema.validate(args, tool['inputSchema'])
            else:
                jsonschema.validate(args, tool['inputSchema'])
            result = await rpc('tools/call', {'name':'manage_calendar', 'arguments':args})
            if success:
                assert not result['result'].get('isError'), result
            else:
                rejected(result)
    asyncio.run(run())
    assert len(builds) == int(success)
    assert len(wire[0]) == int(success)
    if success:
        body = wire[0][0][2]
        assert json.loads(body) == {k:v for k,v in args.items() if k != 'action'}
        if kind == 'boundary': assert len(body.encode()) == 16384


@pytest.mark.parametrize('index', [0, 3])
def test_toolset_mcp_page_token_schema_and_encoding(index, wire):
    import jsonschema
    from urllib.parse import parse_qsl, urlsplit
    from upstream_test_tasks_create_mcp import session
    async def run():
        async with session(s.ToolSetPolicy(TOOLS)) as (rpc, _, __):
            tools = (await rpc('tools/list'))['result']['tools']
            name = TOOLS[index].rsplit('.',1)[1]
            schema = next(t for t in tools if t['name'] == name)['inputSchema']
            args = {'page_token':'has space+a/b==%20&key=no'}
            jsonschema.validate(args, schema)
            result = await rpc('tools/call', {'name':name, 'arguments':args})
            assert not result['result'].get('isError'), result
            pairs = parse_qsl(urlsplit(wire[0][0][1]).query)
            assert dict(pairs)['pageToken'] == args['page_token']
            assert len(pairs) == len(dict(pairs))
    asyncio.run(run())


@pytest.mark.parametrize('index', [0, 3])
@pytest.mark.parametrize('token', ['😀' * 8192, '\ud800', 'bad\x01'])
def test_page_token_preflight_denies_unencodable_or_oversize(index, token, wire, monkeypatch):
    import auth.google_auth as ga
    builds = []
    def forbidden(*args, **kwargs):
        builds.append(True)
        trap()
    monkeypatch.setattr(ga, 'build_google_service', forbidden)
    with selected():
        try:
            call(TOOLS[index], {'page_token': token})
        except Exception:
            pass
    assert builds == []
    assert wire[0] == []
