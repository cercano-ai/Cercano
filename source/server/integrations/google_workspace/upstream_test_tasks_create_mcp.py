"""Offline explicit-policy factory: real ASGI MCP and pinned Tasks discovery."""
import asyncio
import base64
import hashlib
import http.client
import json
import secrets
import time
from contextlib import asynccontextmanager

import httpx
import pytest

# Install the existing audit guard before upstream imports; reuse auth sentinels
# and the synthetic lowest-level connection (not a fake discovery/service).
from upstream_test_strict import sentinels, trap, fixture_policy
from upstream_test_tasks_create import wire, SCOPE
from cercano_google_strict import private_admission as a
from cercano_google_strict import upstream_strict as s
from cercano_google_strict.workspace_app import create_private_workspace_app


@asynccontextmanager
async def session(policy):
    app = create_private_workspace_app(policy)
    owner = a._Owner(policy.scopes)
    private = a.PrivateAdmissionMiddleware(app, _owner=owner)
    incoming, outgoing = asyncio.Queue(), asyncio.Queue()
    lifespan = asyncio.create_task(private({'type': 'lifespan'}, incoming.get, outgoing.put))
    await incoming.put({'type': 'lifespan.startup'})
    assert (await outgoing.get())['type'] == 'lifespan.startup.complete'
    try:
        async with httpx.AsyncClient(transport=httpx.ASGITransport(app=private),
                                    base_url='http://private.invalid') as client:
            async def rpc(method, params=None, grants=None, expected_status=200):
                body = json.dumps(dict(jsonrpc='2.0', id=1, method=method,
                                       params=params or {})).encode()
                now = int(time.time())
                record = dict(version=1,
                    bearer_sha256=hashlib.sha256(b'synthetic-test-token').hexdigest(),
                    body_sha256=hashlib.sha256(body).hexdigest(),
                    endpoint='http://private.invalid/mcp', method='POST', target='/mcp', session=None,
                    protocol_headers={'mcp-protocol-version': None, 'content-type': 'application/json',
                                      'accept': 'application/json, text/event-stream'},
                    nonce=secrets.token_urlsafe(24), generation='g'*22,
                    credential_revision='r'*22, connection='c'*22, client_id='trusted-client',
                    subject='subject', email='test@example.invalid',
                    granted_scopes=list(policy.scopes if grants is None else grants),
                    issued_at=now, accept_until=now+20, token_expires_at=now+600)
                response = await client.post('/mcp', content=body, headers={
                    'authorization': 'Bearer synthetic-test-token', 'content-type': 'application/json',
                    'accept': 'application/json, text/event-stream',
                    'x-cercano-private-metadata': base64.b64encode(json.dumps(record).encode()).decode()})
                assert a._context.get(None) is None and s._policy.get() is None
                assert response.status_code == expected_status, response.text
                if expected_status != 200:
                    return response
                text = response.text
                result = (json.loads(next(line[6:] for line in text.splitlines()
                                         if line.startswith('data: ')))
                          if text.startswith('event:') else response.json())
                assert 'synthetic-test-token' not in str(result)
                return result
            initialized = await rpc('initialize', {'protocolVersion': '2025-03-26',
                'capabilities': {}, 'clientInfo': {'name': 'offline-test', 'version': '1'}})
            assert initialized['result']['protocolVersion'] == '2025-03-26'
            yield rpc, app, client
    finally:
        await incoming.put({'type': 'lifespan.shutdown'})
        assert (await outgoing.get())['type'] == 'lifespan.shutdown.complete'
        await lifespan
        owner.close()
    assert a._context.get(None) is None and s._policy.get() is None


def rejected(result):
    assert 'error' in result or result['result'].get('isError'), result


def test_factory_policy_inventories_and_create(wire):
    calls, _ = wire
    async def run():
        # Separate factories, same process: no union or global inventory leakage.
        for policy, name, properties in [
            (fixture_policy(), 'list_task_lists', {'max_results', 'page_token'}),
            (s.TasksCreatePolicy(), 'manage_task_list', {'action', 'title'}),
        ]:
            async with session(policy) as (rpc, app, client):
                listing = await rpc('tools/list')
                tools = listing['result']['tools']
                assert [tool['name'] for tool in tools] == [name]
                assert set(tools[0]['inputSchema']['properties']) == properties
                other = 'list_task_lists' if name == 'manage_task_list' else 'manage_task_list'
                rejected(await rpc('tools/call', {'name': other, 'arguments': {}}))
                assert calls == []
                if name == 'manage_task_list':
                    result = await rpc('tools/call', {'name': name,
                        'arguments': {'action': 'create', 'title': 'Offline list'}})
                    assert not result['result'].get('isError'), result
                    assert 'Task List Created for test@example.invalid' in str(result)
                    assert 'offline-id' in str(result)
                # Check resource app itself, not just admission's route rejection.
                async with httpx.AsyncClient(transport=httpx.ASGITransport(app=app),
                                            base_url='http://private.invalid') as bare:
                    for path in ('/auth', '/login', '/token', '/store', '/oauth2callback',
                                 '/.well-known/oauth-authorization-server'):
                        assert (await client.get(path)).status_code == 403
                        assert (await bare.get(path)).status_code == 404
    asyncio.run(run())
    assert len(calls) == 1
    method, uri, body, headers = calls[0]
    assert method == 'POST'
    assert uri == 'https://tasks.googleapis.com/tasks/v1/users/@me/lists?alt=json'
    assert body == '{"title": "Offline list"}'
    assert headers['authorization'] == 'Bearer synthetic-test-token'


@pytest.mark.parametrize('arguments', [
    {'action': 'update'}, {'action': 'delete'}, {'action': 'clear_completed'},
    {'action': 'list'}, {'action': 'CREATE'},
    {'service': 'injected'}, {'user_google_email': 'forged@example.invalid'},
    {'task_list_id': None}, {'task_list_id': 'unused'}, {'title': 123},
    {'title': None}, {'title': ''}, {'unexpected': True},
])
def test_create_mcp_rejects_before_service(monkeypatch, wire, arguments):
    import auth.google_auth as ga
    builds = []
    def forbidden(*args, **kwargs):
        builds.append(True)
        trap()
    monkeypatch.setattr(ga, 'build_google_service', forbidden)
    async def run():
        async with session(s.TasksCreatePolicy()) as (rpc, _, __):
            params = {'action': 'create', 'title': 'Offline list'}
            params.update(arguments)
            rejected(await rpc('tools/call', {'name': 'manage_task_list', 'arguments': params}))
    asyncio.run(run())
    assert builds == []  # Tool errors cannot hide a caught service-construction attempt.
    assert wire[0] == []


@pytest.mark.parametrize('grants', [[], ['https://www.googleapis.com/auth/tasks.readonly']])
def test_create_mcp_grant_mismatch_no_dispatch(monkeypatch, wire, grants):
    import auth.google_auth as ga
    builds = []
    def forbidden(*args, **kwargs):
        builds.append(True)
        trap()
    monkeypatch.setattr(ga, 'build_google_service', forbidden)
    async def run():
        async with session(s.TasksCreatePolicy()) as (rpc, _, __):
            await rpc('tools/call', {'name': 'manage_task_list',
                'arguments': {'action': 'create', 'title': 'Offline list'}},
                grants=grants, expected_status=403)
    asyncio.run(run())
    assert builds == []
    assert wire[0] == []


@pytest.mark.parametrize('outcome', [401, 403, http.client.BadStatusLine('drop')],
                         ids=['401', '403', 'drop'])
def test_create_mcp_single_attempt(wire, outcome):
    calls, response = wire
    response[0] = outcome
    async def run():
        async with session(s.TasksCreatePolicy()) as (rpc, _, __):
            result = await rpc('tools/call', {'name': 'manage_task_list',
                'arguments': {'action': 'create', 'title': 'Offline list'}})
            rejected(result)
            if outcome in (401, 403):
                assert s.CREDENTIAL_UNAVAILABLE in str(result)
    asyncio.run(run())
    assert len(calls) == 1


@pytest.mark.parametrize('cancel', [False, True], ids=['exception', 'cancellation'])
def test_factory_restores_outer_policy_on_failure(monkeypatch, cancel):
    from fastmcp import FastMCP
    outer = fixture_policy()
    create = s.TasksCreatePolicy()
    async def failing(scope, receive, send):
        assert s._policy.get() is create
        raise asyncio.CancelledError() if cancel else RuntimeError('synthetic ASGI failure')
    monkeypatch.setattr(FastMCP, 'http_app', lambda *args, **kwargs: failing)
    app = create_private_workspace_app(create)
    async def run():
        token = s._policy.set(outer)
        try:
            with pytest.raises(asyncio.CancelledError if cancel else RuntimeError):
                await app({'type': 'http'}, None, None)
            assert s._policy.get() is outer
        finally:
            s._policy.reset(token)
        assert s._policy.get() is None
    asyncio.run(run())


def test_fastmcp_preserves_raw_arguments_and_pinned_callable(monkeypatch, wire):
    from cercano_google_strict import policy_tasks_calendar as p
    from fastmcp.tools.function_tool import FunctionTool
    from gtasks.tasks_tools import manage_task_list
    seen, registered = [], []
    original_preflight = p.preflight
    original_from = FunctionTool.from_function.__func__
    def preflight(tool, arguments):
        seen.append(dict(arguments))
        return original_preflight(tool, arguments)
    def from_function(cls, fn, *args, **kwargs):
        registered.append(fn)
        return original_from(cls, fn, *args, **kwargs)
    monkeypatch.setattr(p, 'preflight', preflight)
    monkeypatch.setattr(FunctionTool, 'from_function', classmethod(from_function))
    async def run():
        async with session(s.TasksCreatePolicy()) as (rpc, _, __):
            result = await rpc('tools/call', {'name': 'manage_task_list',
                'arguments': {'action': 'create', 'title': 'Offline list'}})
            assert not result['result'].get('isError'), result
    asyncio.run(run())
    assert registered == [manage_task_list]
    assert seen == [{'action': 'create', 'title': 'Offline list'}]
    assert len(wire[0]) == 1


def test_discovery_contract_matches_strict_create_preflight(wire):
    from jsonschema import Draft202012Validator
    from cercano_google_strict import policy_tasks_calendar as p
    from fastmcp.tools.function_tool import FunctionTool
    from gtasks.tasks_tools import list_task_lists

    async def run():
        async with session(s.TasksCreatePolicy()) as (rpc, _, __):
            tool, = (await rpc('tools/list'))['result']['tools']
            assert 'create' in tool['description'].lower()
            assert not any(word in tool['description'].lower()
                           for word in ('update', 'delete', 'clear'))
            schema = tool['inputSchema']
            assert schema['type'] == 'object'
            assert set(schema['properties']) == {'action', 'title'}
            assert set(schema['required']) == {'action', 'title'}
            assert schema['additionalProperties'] is False
            action = schema['properties']['action']
            assert action.get('const') == 'create' or action.get('enum') == ['create']
            title = schema['properties']['title']
            assert title['type'] == 'string'
            assert title['minLength'] == 1 and title['maxLength'] == 1024
            assert all('default' not in prop and 'anyOf' not in prop
                       for prop in schema['properties'].values())
            Draft202012Validator.check_schema(schema)
            validator = Draft202012Validator(schema)
            valid = [{'action': 'create', 'title': value} for value in
                     ('A', 'Offline list', 'x' * 1024, 'é😀', ' \t\n\r', '\x7f')]
            invalid = [
                {}, {'action': 'create'}, {'title': 'New'},
                {'action': 'update', 'task_list_id': 'id', 'title': 'New'},
                {'action': 'create', 'title': None},
                {'action': 'create', 'title': 'New', 'task_list_id': None},
            ]
            invalid += [dict(action=value, title='New') for value in
                        ('delete', 'clear_completed', 'CREATE', None, 1)]
            invalid += [dict(action='create', title=value) for value in
                        ('', 'x' * 1025, 123, True, [], {})]
            invalid += [dict(action='create', title='New', **{key: 'injected'})
                        for key in ('service', 'user_google_email', 'unexpected')]
            invalid += [dict(action='create', title='a' + chr(code) + 'b')
                        for code in range(32) if code not in (9, 10, 13)]
            for arguments in valid + invalid:
                expected = arguments in valid
                assert validator.is_valid(arguments) is expected, arguments
                if expected:
                    p.preflight('gtasks.tasks_tools.manage_task_list', arguments)
                    result = await rpc('tools/call', {'name': 'manage_task_list',
                                                     'arguments': arguments})
                    assert not result['result'].get('isError'), result
                else:
                    # Strict decorator also enforces create-only action and
                    # signature binding; broad policy preflight alone does not.
                    rejected(await rpc('tools/call', {'name': 'manage_task_list',
                                                     'arguments': arguments}))
        # Create discovery must not mutate the original list policy contract.
        async with session(fixture_policy()) as (rpc, _, __):
            tool, = (await rpc('tools/list'))['result']['tools']
            original = FunctionTool.from_function(list_task_lists)
            assert tool['inputSchema'] == original.parameters
            assert tool['description'] == original.description
    asyncio.run(run())
    assert len(wire[0]) == 6
    assert [json.loads(call[2])['title'] for call in wire[0]] == [
        'A', 'Offline list', 'x' * 1024, 'é😀', ' \t\n\r', '\x7f']


def test_factory_has_no_default_or_untrusted_policy():
    with pytest.raises(TypeError):
        create_private_workspace_app()
    for policy in (None, {}, object()):
        with pytest.raises(a.AdmissionDenied):
            create_private_workspace_app(policy)
